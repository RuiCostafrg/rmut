use sha2::{Digest, Sha256};
use std::fmt::Write as _;
use std::io;
use std::ops::Range;
use tree_sitter::{Node, Parser};

pub struct Mutation<'a> {
    pub id: String,
    pub line: usize,
    pub original: &'a str,
    pub replacement: &'static str,
    start: usize,
    end: usize,
    switch: Option<Range<usize>>,
}

impl Mutation<'_> {
    pub fn apply(&self, source: &str) -> String {
        let left = &source[..self.start];
        let right = &source[self.end..];
        let before = separator(left, self.replacement);
        let after = separator(self.replacement, right);
        format!("{left}{before}{}{after}{right}", self.replacement)
    }
}

fn separator(left: &str, right: &str) -> &'static str {
    match (left.as_bytes().last(), right.as_bytes().first()) {
        (Some(&left), Some(&right)) if tokens_merge(left, right) => " ",
        _ => "",
    }
}

/// Whether two adjacent C# tokens would be read as one operator or a comment
/// opener. `verification/prove.sh` proves this against the C# operator table.
fn tokens_merge(left: u8, right: u8) -> bool {
    match right {
        b'=' => matches!(
            left,
            b'+' | b'-' | b'*' | b'/' | b'%' | b'&' | b'|' | b'^' | b'!' | b'=' | b'<' | b'>'
        ),
        b'>' => matches!(left, b'-' | b'='),
        b'*' => left == b'/',
        b'+' | b'-' | b'&' | b'|' | b'<' | b'/' | b'?' | b':' | b'.' => left == right,
        _ => false,
    }
}

// Restrict switching to whole expression-bodied methods with built-in integer
// operands. Other contexts can depend on constant folding or contextual typing.
fn switch_range(node: Node<'_>, source: &str) -> Option<Range<usize>> {
    let arrow = node
        .parent()
        .filter(|parent| parent.kind() == "arrow_expression_clause")?;
    let method = arrow
        .parent()
        .filter(|parent| parent.kind() == "method_declaration")?;
    let text = |node: Node<'_>| &source[node.byte_range()];
    let expression = text(node);
    if expression.contains(['\r', '\n', '\u{85}', '\u{2028}', '\u{2029}'])
        || expression.contains("//")
        || expression.contains("/*")
        || !matches!(text(method.child_by_field_name("returns")?), "int" | "bool")
    {
        return None;
    }

    let parameters = method.child_by_field_name("parameters")?;
    let mut cursor = parameters.walk();
    let integers: Vec<_> = parameters
        .named_children(&mut cursor)
        .filter(|parameter| parameter.child_by_field_name("type").map(text) == Some("int"))
        .filter_map(|parameter| parameter.child_by_field_name("name").map(text))
        .collect();
    for side in ["left", "right"] {
        let operand = node.child_by_field_name(side)?;
        let value = text(operand);
        match operand.kind() {
            "identifier" if integers.contains(&value) => {}
            "integer_literal" if value.parse::<i32>().is_ok() => {}
            _ => return None,
        }
    }
    Some(node.byte_range())
}

pub fn instrument(source: &str, mutations: &[Mutation<'_>], selector: &str) -> Option<String> {
    let mut end = 0;
    let mut instrumented = String::new();
    // Discovery keeps all alternatives for one operator adjacent. Emit one
    // conditional chain for its expression so only the selected alternative runs.
    for alternatives in mutations.chunk_by(|a, b| a.start == b.start) {
        let Some(range) = &alternatives[0].switch else {
            continue;
        };
        instrumented.push_str(&source[end..range.start]);
        instrumented.push('(');
        for mutant in alternatives {
            let left = &source[range.start..mutant.start];
            let right = &source[mutant.end..range.end];
            write!(
                instrumented,
                "(global::System.Environment.GetEnvironmentVariable(\"{selector}\") == \"{}\") ? ({left}{}{right}) : ",
                mutant.id, mutant.replacement
            )
            .expect("writing to a String cannot fail");
        }
        instrumented.push('(');
        instrumented.push_str(&source[range.clone()]);
        instrumented.push_str("))");
        end = range.end;
    }
    if instrumented.is_empty() {
        return None;
    }
    instrumented.push_str(&source[end..]);
    Some(instrumented)
}

impl Mutation<'_> {
    pub fn can_switch(&self) -> bool {
        self.switch.is_some()
    }
}

fn replacements(operator: &str) -> &'static [&'static str] {
    match operator {
        "+" => &["-"],
        "-" => &["+"],
        "*" => &["/"],
        "%" | "/" => &["*"],
        "==" => &["!="],
        "!=" => &["=="],
        "<" => &[">", "<="],
        "<=" => &[">", "<"],
        ">" => &["<", ">="],
        ">=" => &["<", ">"],
        "&&" => &["||"],
        "||" => &["&&"],
        _ => &[],
    }
}

pub struct Discovery<'a> {
    pub mutations: Vec<Mutation<'a>>,
    pub can_instrument: bool,
}

/// The grammar reads `(a) - b` as a cast of `-b`. C# reads it as a cast only when
/// the parentheses cannot hold an expression, as in `(int)-b`. Return the binary
/// operator that such a node hides.
fn operator_read_as_cast(node: Node<'_>, source: &str) -> Option<Range<usize>> {
    let target = node.child_by_field_name("type")?;
    let is_expression = match target.kind() {
        "identifier" | "qualified_name" => true,
        // `a[0]` is an element access. `a[]` can only be a type.
        "array_type" => target
            .child_by_field_name("rank")
            .is_some_and(|rank| rank.named_child_count() > 0),
        _ => false,
    };
    if !is_expression {
        return None;
    }
    let mut value = node.child_by_field_name("value")?;
    while value.kind() == "prefix_unary_expression" {
        let operator = value.child(0)?.byte_range();
        match &source[operator.clone()] {
            // `(a)++ - b` hides the binary operator behind a postfix one.
            "++" | "--" => value = value.named_child(0)?,
            "+" | "-" | "*" => return Some(operator),
            "&" if source[operator.start..].starts_with("&&") => {
                return Some(operator.start..operator.end + 1)
            }
            _ => return None,
        }
    }
    None
}

/// Look for switchable mutations only when `switched` is set, so that fresh runs
/// do not pay for it.
pub fn discover<'a>(
    parser: &mut Parser,
    path: &str,
    source: &'a str,
    switched: bool,
) -> io::Result<Discovery<'a>> {
    let tree = parser
        .parse(source, None)
        .ok_or_else(|| io::Error::other("C# parsing failed"))?;
    if tree.root_node().has_error() {
        return Err(io::Error::other(
            "C# syntax is unsupported by the Rust parser",
        ));
    }
    let mut cursor = tree.walk();
    let mut operators = Vec::new();
    let mut can_instrument = switched;
    'walk: loop {
        let node = cursor.node();
        if node.kind() == "preproc_if" || node.kind() == "#if" {
            return Err(io::Error::other("conditional compilation is unsupported"));
        }
        // A project-local type can shadow the framework selector even when
        // the compiler's type-conflict warning has been suppressed.
        if can_instrument
            && matches!(
                node.kind(),
                "class_declaration"
                    | "struct_declaration"
                    | "record_declaration"
                    | "interface_declaration"
                    | "enum_declaration"
                    | "delegate_declaration"
            )
            && node.child_by_field_name("name").is_some_and(|name| {
                let name = &source[name.byte_range()];
                name.trim_start_matches('@') == "Environment" || name.contains('\\')
            })
        {
            can_instrument = false;
        }
        if node.kind() == "binary_expression" {
            if let Some(operator) = node
                .child_by_field_name("operator")
                .filter(|op| !op.is_missing())
            {
                let switch = if switched {
                    switch_range(node, source)
                } else {
                    None
                };
                operators.push((operator.byte_range(), switch));
            }
        }
        if node.kind() == "cast_expression" {
            operators.extend(operator_read_as_cast(node, source).map(|operator| (operator, None)));
        }
        if cursor.goto_first_child() {
            continue;
        }
        loop {
            if cursor.goto_next_sibling() {
                break;
            }
            if !cursor.goto_parent() {
                break 'walk;
            }
        }
    }

    operators.sort_unstable_by_key(|(range, _)| range.start);
    let mut offset = 0;
    let mut line = 1;
    let mut previous = 0;
    let mut mutations = Vec::new();
    for (range, switch) in operators {
        let original = &source[range.clone()];
        let alternatives = replacements(original);
        if alternatives.is_empty() {
            continue;
        }
        let prefix = &source[previous..range.start];
        offset += prefix.encode_utf16().count();
        line += prefix
            .matches(['\r', '\n', '\u{85}', '\u{2028}', '\u{2029}'])
            .count()
            - prefix.matches("\r\n").count();
        previous = range.start;
        for &replacement in alternatives {
            let identity = format!("{offset}:{original}:{replacement}:{path}");
            let id = format!("{:X}", Sha256::digest(identity.as_bytes()));
            mutations.push(Mutation {
                id,
                line,
                original,
                replacement,
                start: range.start,
                end: range.end,
                switch: switch.clone(),
            });
        }
    }
    Ok(Discovery {
        mutations,
        can_instrument,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    fn edits(expression: &str) -> Vec<String> {
        let source = format!("class C {{ object M() => {expression}; }}");
        let mut parser = Parser::new();
        parser
            .set_language(&tree_sitter_c_sharp::LANGUAGE.into())
            .unwrap();
        let mutations = discover(&mut parser, "C.cs", &source, false)
            .unwrap()
            .mutations;
        mutations
            .iter()
            .map(|mutation| {
                let edited = mutation.apply(&source);
                edited["class C { object M() => ".len()..edited.len() - "; }".len()].to_owned()
            })
            .collect()
    }

    #[test]
    fn finds_operators_after_a_parenthesized_operand() {
        for (expression, expected) in [
            ("(a) + b", vec!["(a) - b"]),
            ("(a) - 1", vec!["(a) + 1"]),
            ("(a.B) * b", vec!["(a.B) / b"]),
            ("(a[0]) - b", vec!["(a[0]) + b"]),
            ("(a) && b", vec!["(a) || b"]),
            ("(a) - -b", vec!["(a) + -b"]),
            ("(a)-- - b", vec!["(a)-- + b"]),
            ("(a) - b - c", vec!["(a) + b - c", "(a) - b + c"]),
        ] {
            assert_eq!(edits(expression), expected, "{expression}");
        }
    }

    #[test]
    fn leaves_casts_unchanged() {
        for expression in [
            "(int)-b",
            "(a?)-b",
            "(a[])-b",
            "(global::A)-b",
            "(A)(-1)",
            "(A)b",
            "(a) & b",
        ] {
            assert!(edits(expression).is_empty(), "{expression}");
        }
    }
}

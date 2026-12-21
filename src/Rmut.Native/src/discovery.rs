use sha2::{Digest, Sha256};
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

fn replacement(operator: &str) -> Option<&'static str> {
    match operator {
        "+" => Some("-"),
        "-" => Some("+"),
        "*" => Some("/"),
        "%" => Some("*"),
        "/" => Some("*"),
        "==" => Some("!="),
        "!=" => Some("=="),
        "<" => Some("<="),
        "<=" => Some("<"),
        ">" => Some(">="),
        ">=" => Some(">"),
        "&&" => Some("||"),
        "||" => Some("&&"),
        _ => None,
    }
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

pub fn discover<'a>(
    parser: &mut Parser,
    path: &str,
    source: &'a str,
) -> io::Result<Vec<Mutation<'a>>> {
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
    'walk: loop {
        let node = cursor.node();
        if node.kind() == "preproc_if" || node.kind() == "#if" {
            return Err(io::Error::other("conditional compilation is unsupported"));
        }
        if node.kind() == "binary_expression" {
            if let Some(operator) = node
                .child_by_field_name("operator")
                .filter(|op| !op.is_missing())
            {
                operators.push(operator.byte_range());
            }
        }
        if node.kind() == "cast_expression" {
            operators.extend(operator_read_as_cast(node, source));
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

    operators.sort_unstable_by_key(|range| range.start);
    let mut offset = 0;
    let mut line = 1;
    let mut previous = 0;
    Ok(operators
        .into_iter()
        .filter_map(|range| {
            let original = &source[range.clone()];
            let replacement = replacement(original)?;
            let prefix = &source[previous..range.start];
            offset += prefix.encode_utf16().count();
            line += prefix
                .matches(['\r', '\n', '\u{85}', '\u{2028}', '\u{2029}'])
                .count()
                - prefix.matches("\r\n").count();
            previous = range.start;
            let identity = format!("{offset}:{original}:{replacement}:{path}");
            let id = format!("{:X}", Sha256::digest(identity.as_bytes()));
            Some(Mutation {
                id,
                line,
                original,
                replacement,
                start: range.start,
                end: range.end,
            })
        })
        .collect())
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
        let mutations = discover(&mut parser, "C.cs", &source).unwrap();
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

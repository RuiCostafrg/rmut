use sha2::{Digest, Sha256};
use std::collections::BTreeMap;
use std::fmt::Write;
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
        let rest = &source[self.end..];
        let needs_space = match self.replacement {
            "+" | "-" => rest.starts_with(self.replacement),
            "/" => rest.starts_with(['/', '*']),
            _ => false,
        };
        let space = if needs_space { " " } else { "" };
        format!(
            "{}{replacement}{space}{rest}",
            &source[..self.start],
            replacement = self.replacement
        )
    }
}

// Switch only complete expression-bodied methods with known primitive operands.
fn switch_range(mut node: Node<'_>, source: &str) -> Option<Range<usize>> {
    while let Some(parent) = node
        .parent()
        .filter(|parent| parent.kind() == "binary_expression")
    {
        node = parent;
    }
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
    {
        return None;
    }

    let parameters = method.child_by_field_name("parameters")?;
    let mut cursor = parameters.walk();
    let primitives: Vec<_> = parameters
        .named_children(&mut cursor)
        .filter_map(|parameter| {
            Some((
                text(parameter.child_by_field_name("name")?),
                text(parameter.child_by_field_name("type")?),
            ))
        })
        .collect();

    fn is_integer(node: Node<'_>, source: &str, primitives: &[(&str, &str)]) -> bool {
        let value = &source[node.byte_range()];
        match node.kind() {
            "identifier" => primitives.contains(&(value, "int")),
            "integer_literal" => value.parse::<i32>().is_ok(),
            "binary_expression" => {
                node.child_by_field_name("operator")
                    .is_some_and(|operator| {
                        matches!(&source[operator.byte_range()], "+" | "-" | "*" | "/" | "%")
                    })
                    && ["left", "right"].iter().all(|side| {
                        node.child_by_field_name(side)
                            .is_some_and(|operand| is_integer(operand, source, primitives))
                    })
            }
            _ => false,
        }
    }

    let operator = text(node.child_by_field_name("operator")?);
    let left = node.child_by_field_name("left")?;
    let right = node.child_by_field_name("right")?;
    let eligible = match (text(method.child_by_field_name("returns")?), operator) {
        ("int", "+" | "-" | "*" | "/" | "%") => is_integer(node, source, &primitives),
        ("bool", "==" | "!=" | "<" | "<=" | ">" | ">=") => {
            [left, right].into_iter().all(|operand| {
                operand.kind() != "binary_expression" && is_integer(operand, source, &primitives)
            })
        }
        ("bool", "&&" | "||") => [left, right].into_iter().all(|operand| {
            operand.kind() == "identifier" && primitives.contains(&(text(operand), "bool"))
        }),
        _ => false,
    };
    eligible.then(|| node.byte_range())
}

pub fn instrument(source: &str, mutations: &[Mutation<'_>], selector: &str) -> Option<String> {
    let mut expressions = BTreeMap::<_, Vec<_>>::new();
    for mutant in mutations {
        if let Some(range) = &mutant.switch {
            expressions
                .entry((range.start, range.end))
                .or_default()
                .push(mutant);
        }
    }
    if expressions.is_empty() {
        return None;
    }

    let mut result = String::new();
    let mut cursor = 0;
    for ((start, end), mutants) in expressions {
        result.push_str(&source[cursor..start]);
        result.push('(');
        for mutant in mutants {
            let left = &source[start..mutant.start];
            let right = &source[mutant.end..end];
            write!(result,
                "global::System.Environment.GetEnvironmentVariable(\"{selector}\") == \"{}\" ? ({left} {} {right}) : ",
                mutant.id, mutant.replacement).expect("writing to String cannot fail");
        }
        result.push('(');
        result.push_str(&source[start..end]);
        result.push_str("))");
        cursor = end;
    }
    result.push_str(&source[cursor..]);
    Some(result)
}

impl Mutation<'_> {
    pub fn can_switch(&self) -> bool {
        self.switch.is_some()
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

pub struct Discovery<'a> {
    pub mutations: Vec<Mutation<'a>>,
    pub can_instrument: bool,
}

pub fn discover<'a>(parser: &mut Parser, path: &str, source: &'a str) -> io::Result<Discovery<'a>> {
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
    let mut can_instrument = true;
    'walk: loop {
        let node = cursor.node();
        if node.kind() == "preproc_if" || node.kind() == "#if" {
            return Err(io::Error::other("conditional compilation is unsupported"));
        }
        // A project-local type can shadow the framework selector even when
        // the compiler's type-conflict warning has been suppressed.
        if matches!(
            node.kind(),
            "class_declaration"
                | "struct_declaration"
                | "record_declaration"
                | "interface_declaration"
                | "enum_declaration"
                | "delegate_declaration"
        ) && node.child_by_field_name("name").is_some_and(|name| {
            let name = &source[name.byte_range()];
            name.trim_start_matches('@') == "Environment" || name.contains('\\')
        }) {
            can_instrument = false;
        }
        if node.kind() == "binary_expression" {
            if let Some(operator) = node
                .child_by_field_name("operator")
                .filter(|op| !op.is_missing())
            {
                operators.push((operator.byte_range(), switch_range(node, source)));
            }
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
    let mutations = operators
        .into_iter()
        .filter_map(|(range, switch)| {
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
                switch,
            })
        })
        .collect();
    Ok(Discovery {
        mutations,
        can_instrument,
    })
}

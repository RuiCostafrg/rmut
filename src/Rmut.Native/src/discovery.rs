mod stryker;

use sha2::{Digest, Sha256};
use std::borrow::Cow;
use std::collections::BTreeMap;
use std::fmt::Write;
use std::io;
use std::ops::Range;
use tree_sitter::{Node, Parser};

pub struct Mutation<'a> {
    pub id: String,
    pub line: usize,
    pub original: &'a str,
    pub replacement: Cow<'a, str>,
    pub offset: usize,
    pub block: bool,
    block_epilogue: bool,
    start: usize,
    end: usize,
    switch: Option<SwitchRange>,
}

impl Mutation<'_> {
    pub fn apply(&self, source: &str) -> String {
        let left = &source[..self.start];
        let right = &source[self.end..];
        let replacement = if self.block_epilogue {
            "{ return default; }"
        } else {
            self.replacement.as_ref()
        };
        let before = token_separator(left, replacement);
        let after = token_separator(replacement, right);
        format!("{left}{before}{replacement}{after}{right}")
    }
}

fn token_separator(left: &str, right: &str) -> &'static str {
    match (left.as_bytes().last(), right.as_bytes().first()) {
        (Some(b'+'), Some(b'+'))
        | (Some(b'-'), Some(b'-'))
        | (Some(b'/'), Some(b'/' | b'*'))
        | (Some(b'&'), Some(b'&'))
        | (Some(b'|'), Some(b'|')) => " ",
        _ => "",
    }
}

#[derive(Clone)]
struct SwitchRange {
    expression: Range<usize>,
    kind: SwitchKind,
}

#[derive(Clone, Copy, PartialEq, Eq, PartialOrd, Ord)]
enum SwitchKind {
    Expression,
    Condition,
    Constructor,
    ReturnDefault,
    Statement,
    Getter { start: usize, end: usize },
}

fn switch_range(node: Node<'_>, source: &str) -> Option<SwitchRange> {
    switch_range_with_project_shapes(node, source, false)
}

fn switch_range_with_project_shapes(
    mut node: Node<'_>,
    source: &str,
    allow_project_shapes: bool,
) -> Option<SwitchRange> {
    while let Some(parent) = node
        .parent()
        .filter(|parent| parent.kind() == "binary_expression")
    {
        node = parent;
    }
    let text = |node: Node<'_>| &source[node.byte_range()];
    let expression = text(node);
    if expression.contains(['\r', '\n', '\u{85}', '\u{2028}', '\u{2029}'])
        || expression.contains("//")
        || expression.contains("/*")
    {
        return None;
    }

    let parent = node.parent()?;
    if parent.kind() == "if_statement" && parent.child_by_field_name("condition") == Some(node) {
        return (is_supported_guard(node, source)
            || (allow_project_shapes && is_simple_condition(node)))
        .then(|| SwitchRange {
            expression: node.byte_range(),
            kind: SwitchKind::Condition,
        });
    }

    // Expression-bodied methods still require known primitive operands.
    let arrow = (parent.kind() == "arrow_expression_clause").then_some(parent)?;
    let owner = arrow.parent()?;
    if allow_project_shapes && owner.kind() == "property_declaration" {
        let semicolon = arrow.next_sibling().filter(|token| token.kind() == ";")?;
        let is_bool = owner
            .child_by_field_name("type")
            .is_some_and(|ty| text(ty) == "bool");
        let is_comparison = node
            .child_by_field_name("operator")
            .is_some_and(|op| matches!(op.kind(), "<" | "<=" | ">" | ">=" | "==" | "!="));
        return (is_bool
            && is_comparison
            && is_simple_condition(node)
            && !source[arrow.start_byte()..semicolon.end_byte()]
                .contains(['\r', '\n', '\u{85}', '\u{2028}', '\u{2029}'])
            && arrow.start_byte() + 2 <= node.start_byte()
            && source[arrow.start_byte() + 2..node.start_byte()]
                .trim()
                .is_empty()
            && source[node.end_byte()..semicolon.start_byte()]
                .trim()
                .is_empty())
        .then(|| SwitchRange {
            expression: node.byte_range(),
            kind: SwitchKind::Getter {
                start: arrow.start_byte(),
                end: semicolon.end_byte(),
            },
        });
    }
    let method = (owner.kind() == "method_declaration").then_some(owner)?;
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
    eligible.then(|| SwitchRange {
        expression: node.byte_range(),
        kind: SwitchKind::Expression,
    })
}

// Keep the full condition together so null checks continue to short-circuit
// the call. Avoid conditions that bind variables or contain other expressions.
fn is_supported_guard(node: Node<'_>, source: &str) -> bool {
    let text = |node: Node<'_>| &source[node.byte_range()];
    let null_check = |node: Node<'_>, expected| {
        let operator = node.child_by_field_name("operator")?;
        let left = node.child_by_field_name("left")?;
        let right = node.child_by_field_name("right")?;
        (text(operator) == expected
            && left.kind() == "identifier"
            && right.kind() == "null_literal")
            .then(|| text(left))
    };

    let guard = || {
        let operator = node.child_by_field_name("operator")?;
        let receiver = null_check(node.child_by_field_name("left")?, "!=")?;
        let negation = node.child_by_field_name("right")?;
        let call = negation.named_child(0)?;
        let member = call.child_by_field_name("function")?;
        let target = member.child_by_field_name("expression")?;
        let args = call.child_by_field_name("arguments")?;
        let argument = args.named_child(0)?;
        Some(
            text(operator) == "&&"
                && negation.kind() == "prefix_unary_expression"
                && text(negation).starts_with('!')
                && call.kind() == "invocation_expression"
                && member.kind() == "member_access_expression"
                && target.kind() == "identifier"
                && text(target) == receiver
                && args.named_child_count() == 1
                && argument.named_child(0).is_some_and(|value| {
                    value.kind() == "identifier" && text(value) == text(argument)
                }),
        )
    };
    null_check(node, "==").is_some() || guard() == Some(true)
}

// Keep each complete condition in its original truth-testing context. This
// grammar excludes bindings (including out arguments), assignments and patterns
// whose definite assignment may be used by the body of an if.
fn is_simple_condition(node: Node<'_>) -> bool {
    fn atom(node: Node<'_>) -> bool {
        match node.kind() {
            "identifier" | "string_literal" | "character_literal" | "integer_literal" => true,
            "member_access_expression" => {
                node.child_by_field_name("expression")
                    .is_some_and(|receiver| receiver.kind() == "predefined_type" || atom(receiver))
                    && node
                        .child_by_field_name("name")
                        .is_some_and(|name| name.kind() == "identifier")
            }
            _ => false,
        }
    }

    fn logical_operand(node: Node<'_>) -> bool {
        match node.kind() {
            "prefix_unary_expression" => {
                node.child(0).is_some_and(|token| token.kind() == "!")
                    && node.named_child(0).is_some_and(atom)
            }
            "invocation_expression" => {
                node.child_by_field_name("function").is_some_and(atom)
                    && node.child_by_field_name("arguments").is_some_and(|args| {
                        let mut cursor = args.walk();
                        let simple = args.named_children(&mut cursor).all(|arg| {
                            arg.kind() == "argument"
                                && arg.child_count() == 1
                                && arg.named_child(0).is_some_and(atom)
                        });
                        simple
                    })
            }
            _ => atom(node),
        }
    }

    let Some(operator) = node.child_by_field_name("operator") else {
        return false;
    };
    let allowed_operand = match operator.kind() {
        "==" | "!=" | "<" | "<=" | ">" | ">=" => atom,
        "&&" | "||" => logical_operand,
        _ => return false,
    };
    ["left", "right"]
        .into_iter()
        .all(|side| node.child_by_field_name(side).is_some_and(allowed_operand))
}

pub fn instrument(
    source: &str,
    mutations: &[Mutation<'_>],
    selector: &str,
    attribute_coverage: bool,
) -> Option<String> {
    let select = |id: &str| {
        if attribute_coverage {
            format!("{selector}_Probe.Select(\"{id}\")")
        } else {
            format!("global::System.Environment.GetEnvironmentVariable(\"{selector}\") == \"{id}\"")
        }
    };
    let mut expressions = BTreeMap::<_, Vec<_>>::new();
    for mutant in mutations {
        if let Some(switch) = &mutant.switch {
            let range = &switch.expression;
            expressions
                .entry((range.start, range.end, switch.kind))
                .or_default()
                .push(mutant);
        }
    }
    if expressions.is_empty() {
        return None;
    }

    let mut result = String::new();
    let mut cursor = 0;
    for ((start, end, kind), mutants) in expressions {
        if start < cursor {
            return None;
        }
        if let SwitchKind::Getter {
            start: arrow,
            end: semicolon,
        } = kind
        {
            // Each return retains the original property's target conversion.
            result.push_str(&source[cursor..arrow]);
            result.push_str("{ get { ");
            for mutant in mutants {
                let left = &source[start..mutant.start];
                let right = &source[mutant.end..end];
                let selected = select(&mutant.id);
                write!(
                    result,
                    "if ({selected}) return {left} {} {right}; ",
                    mutant.replacement
                )
                .expect("writing to String cannot fail");
            }
            write!(result, "return {}; }} }}", &source[start..end])
                .expect("writing to String cannot fail");
            cursor = semicolon;
            continue;
        }
        let boolean_context = kind == SwitchKind::Condition;
        if kind == SwitchKind::Statement {
            result.push_str(&source[cursor..start]);
            result.push_str("{ ");
            for mutant in mutants {
                let left = &source[start..mutant.start];
                let right = &source[mutant.end..end];
                write!(
                    result,
                    "if ({}) {{ {left}{}{right} }} else ",
                    select(&mutant.id),
                    mutant.replacement
                )
                .expect("writing to String cannot fail");
            }
            result.push_str("{ ");
            result.push_str(&source[start..end]);
            result.push_str(" } }");
            cursor = end;
            continue;
        }
        if matches!(kind, SwitchKind::Constructor | SwitchKind::ReturnDefault) {
            let [mutant] = mutants.as_slice() else {
                return None;
            };
            result.push_str(&source[cursor..start]);
            let exit = if kind == SwitchKind::Constructor {
                "return;"
            } else {
                "return default;"
            };
            write!(result, "{{ if ({}) {{ {exit} }}", select(&mutant.id))
                .expect("writing to String cannot fail");
            result.push_str(&source[start + 1..end]);
            cursor = end;
            continue;
        }
        // Each branch remains in a C# boolean context, including dynamic or
        // user-defined truth operators, just as in the original if condition.
        let boolean_conversion = if boolean_context {
            " ? true : false"
        } else {
            ""
        };
        result.push_str(&source[cursor..start]);
        result.push('(');
        for mutant in mutants {
            let left = &source[start..mutant.start];
            let right = &source[mutant.end..end];
            let spacing = if boolean_context { "" } else { " " };
            write!(
                result,
                "{} ? (({left}{spacing}{}{spacing}{right}){boolean_conversion}) : ",
                select(&mutant.id),
                mutant.replacement
            )
            .expect("writing to String cannot fail");
        }
        result.push_str("((");
        result.push_str(&source[start..end]);
        result.push(')');
        result.push_str(boolean_conversion);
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

fn shadows_selector(node: Node<'_>, source: &str) -> bool {
    matches!(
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
    })
}

// Scoped mutation still has to look for selector shadowing in other compiler
// inputs. Inspect declarations without discovering any mutations in them.
pub fn allows_selector(parser: &mut Parser, source: &str) -> bool {
    let Some(tree) = parser.parse(source, None) else {
        return false;
    };
    if tree.root_node().has_error() {
        return false;
    }
    let mut cursor = tree.walk();
    'walk: loop {
        if shadows_selector(cursor.node(), source) {
            return false;
        }
        if cursor.goto_first_child() {
            continue;
        }
        loop {
            if cursor.goto_next_sibling() {
                continue 'walk;
            }
            if !cursor.goto_parent() {
                return true;
            }
        }
    }
}

pub fn discover<'a>(
    parser: &mut Parser,
    path: &str,
    source: &'a str,
    all_operators: bool,
    include_relational_reversals: bool,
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
    let mut edits = Vec::new();
    let mut excluded_end = 0;
    let mut can_instrument = true;
    'walk: loop {
        let node = cursor.node();
        if node.kind() == "preproc_if" || node.kind() == "#if" {
            return Err(io::Error::other("conditional compilation is unsupported"));
        }
        // A project-local type can shadow the framework selector even when
        // the compiler's type-conflict warning has been suppressed.
        if shadows_selector(node, source) {
            can_instrument = false;
        }
        if all_operators
            && node.start_byte() >= excluded_end
            && stryker::skip_stryker_subtree(node, source)
        {
            excluded_end = node.end_byte();
        }
        let included = node.start_byte() >= excluded_end;
        if included && node.kind() == "binary_expression" {
            if let Some(operator) = node
                .child_by_field_name("operator")
                .filter(|op| !op.is_missing())
            {
                let token = &source[operator.byte_range()];
                let baseline = replacement(token);
                let alternatives = if all_operators {
                    match token {
                        "&" => &["|"][..],
                        "|" => &["&"][..],
                        "^" => &["=="][..],
                        "<<" => &[">>", ">>>"][..],
                        ">>" => &["<<", ">>>"][..],
                        ">>>" => &["<<", ">>"][..],
                        "+" if ["left", "right"].into_iter().any(|side| {
                            node.child_by_field_name(side)
                                .is_some_and(stryker::is_string)
                        }) =>
                        {
                            &[]
                        }
                        _ => stryker::replacements(token),
                    }
                } else if include_relational_reversals {
                    match token {
                        "<" => &["<=", ">"],
                        "<=" => &["<", ">"],
                        ">" => &[">=", "<"],
                        ">=" => &[">", "<"],
                        _ => baseline.as_slice(),
                    }
                } else {
                    baseline.as_slice()
                };
                edits.extend(alternatives.iter().map(|&replacement| stryker::Edit {
                    switch: switch_range_with_project_shapes(node, source, !all_operators),
                    block: false,
                    block_epilogue: false,
                    range: operator.byte_range(),
                    replacement: Cow::Borrowed(replacement),
                }));
            }
        }
        if all_operators && included {
            stryker::stryker_edits(node, source, &mut edits);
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

    edits.sort_by_key(|edit| edit.range.start);
    let mut offset = 0;
    let mut line = 1;
    let mut previous = 0;
    let mutations = edits
        .into_iter()
        .map(
            |stryker::Edit {
                 range,
                 replacement,
                 block,
                 block_epilogue,
                 switch,
             }| {
                let original = &source[range.clone()];
                let prefix = &source[previous..range.start];
                offset += prefix.encode_utf16().count();
                line += prefix
                    .matches(['\r', '\n', '\u{85}', '\u{2028}', '\u{2029}'])
                    .count()
                    - prefix.matches("\r\n").count();
                previous = range.start;
                let identity = format!("{offset}:{original}:{replacement}:{path}");
                let id = format!("{:X}", Sha256::digest(identity.as_bytes()));
                Mutation {
                    id,
                    line,
                    original,
                    replacement,
                    start: range.start,
                    end: range.end,
                    switch,
                    offset,
                    block,
                    block_epilogue,
                }
            },
        )
        .collect();
    Ok(Discovery {
        mutations,
        can_instrument,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn instruments_null_guards_as_complete_boolean_conditions() {
        let source = r#"
class Validator {
    bool IsValid(Regex regex, string value) {
        if (value == null) return true;
        if (regex != null && !regex.IsMatch(value)) return false;
        return true;
    }
}
"#;
        let mut parser = Parser::new();
        parser
            .set_language(&tree_sitter_c_sharp::LANGUAGE.into())
            .unwrap();
        let found = discover(&mut parser, "Validator.cs", source, false, false).unwrap();
        assert_eq!(found.mutations.len(), 3);
        assert!(found.mutations.iter().all(Mutation::can_switch));
        let switched = instrument(source, &found.mutations, "SELECTOR", false).unwrap();
        assert!(switched.contains("(value != null) ? true : false"));
        assert!(switched.contains("(regex == null && !regex.IsMatch(value)) ? true : false"));
        assert!(switched.contains("(regex != null || !regex.IsMatch(value)) ? true : false"));
        assert!(switched.contains("(regex != null && !regex.IsMatch(value)) ? true : false"));
    }

    #[test]
    fn keeps_conditions_that_bind_variables_on_fresh_execution() {
        let mut parser = Parser::new();
        parser
            .set_language(&tree_sitter_c_sharp::LANGUAGE.into())
            .unwrap();
        let source =
            "class C { bool M(object x) { if (x is int n && n == 1) return true; return false; } }";
        let found = discover(&mut parser, "C.cs", source, false, false).unwrap();
        assert_eq!(found.mutations.len(), 2);
        assert!(found.mutations.iter().all(|mutant| !mutant.can_switch()));
    }

    #[test]
    fn orders_boundary_and_reversal_as_distinct_mutations() {
        let mut parser = Parser::new();
        parser
            .set_language(&tree_sitter_c_sharp::LANGUAGE.into())
            .unwrap();
        let source = "class C { bool M(int x, int y) => x < y; }";
        let found = discover(&mut parser, "C.cs", source, false, true).unwrap();
        let [boundary, reversal] = found.mutations.as_slice() else {
            panic!("Expected two mutations")
        };
        assert!(boundary.apply(source).contains("x <= y"));
        assert!(reversal.apply(source).contains("x > y"));
        assert_ne!(boundary.id, reversal.id);
        let switched = instrument(source, &found.mutations, "SELECTOR", false).unwrap();
        assert!(switched.contains("x  <=  y"));
        assert!(switched.contains("x  >  y"));
    }

    #[test]
    fn switches_getter_and_whole_token_conditions() {
        let mut parser = Parser::new();
        parser
            .set_language(&tree_sitter_c_sharp::LANGUAGE.into())
            .unwrap();
        let source = r#"
class Lexer {
    bool HasNext => index < words.Count;
    bool Scan(string text, char c, bool inQuotes) {
        if (text == "") return false;
        if (c == '"') return true;
        if (char.IsWhiteSpace(c) && !inQuotes) return false;
        return true;
    }
}
"#;
        let found = discover(&mut parser, "Lexer.cs", source, false, true).unwrap();
        assert_eq!(found.mutations.len(), 5);
        assert!(found.mutations.iter().all(Mutation::can_switch));
        let switched = instrument(source, &found.mutations, "SELECTOR", false).unwrap();
        assert!(switched.contains("bool HasNext { get {"));
        assert!(switched.contains("return index  <=  words.Count;"));
        assert!(switched.contains("return index  >  words.Count;"));
        assert!(switched.contains("(char.IsWhiteSpace(c) || !inQuotes) ? true : false"));
    }

    #[test]
    fn detects_selector_shadowing_in_inactive_sources() {
        let mut parser = Parser::new();
        parser
            .set_language(&tree_sitter_c_sharp::LANGUAGE.into())
            .unwrap();
        assert!(!allows_selector(
            &mut parser,
            "#if X\nnamespace System { class Environment {} }\n#endif"
        ));
        assert!(allows_selector(
            &mut parser,
            "class C { string M() => System.Environment.NewLine; }"
        ));
    }
}

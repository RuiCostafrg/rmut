// Stryker-compatible discovery rules from the verified FluentValidation
// inventory parser at 0ff246c5d2b2348b92eb5c0d80e16ae3ee67e541.
use super::{SwitchKind, SwitchRange};
use std::borrow::Cow;
use std::ops::Range;
use tree_sitter::Node;

pub(super) struct Edit<'a> {
    pub(super) switch: Option<super::SwitchRange>,
    pub(super) block: bool,
    pub(super) block_epilogue: bool,
    pub(super) range: Range<usize>,
    pub(super) replacement: Cow<'a, str>,
}

pub(super) fn replacements(operator: &str) -> &'static [&'static str] {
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

pub(super) fn skip_stryker_subtree(node: Node<'_>, source: &str) -> bool {
    match node.kind() {
        "attribute_list"
        | "global_attribute"
        | "parameter_list"
        | "enum_member_declaration"
        | "using_directive" => true,
        "field_declaration" | "local_declaration_statement" => {
            let mut cursor = node.walk();
            let is_const = node
                .named_children(&mut cursor)
                .any(|child| child.kind() == "modifier" && &source[child.byte_range()] == "const");
            is_const
        }
        _ => false,
    }
}

pub(super) fn is_string(node: Node<'_>) -> bool {
    matches!(
        node.kind(),
        "string_literal"
            | "verbatim_string_literal"
            | "raw_string_literal"
            | "interpolated_string_expression"
    )
}

fn first_syntax_child(node: Node<'_>) -> Option<Node<'_>> {
    let mut cursor = node.walk();
    let child = node
        .named_children(&mut cursor)
        .find(|child| !child.is_extra());
    child
}

fn ancestors(node: Node<'_>) -> impl Iterator<Item = Node<'_>> {
    std::iter::successors(node.parent(), Node::parent)
}

fn contains_syntax(node: Node<'_>, kinds: &[&str]) -> bool {
    if kinds.contains(&node.kind()) {
        return true;
    }
    if matches!(
        node.kind(),
        "lambda_expression" | "anonymous_method_expression"
    ) {
        return false;
    }
    let mut cursor = node.walk();
    let found = node
        .children(&mut cursor)
        .any(|child| contains_syntax(child, kinds));
    found
}

fn return_has_value(node: Node<'_>) -> bool {
    node.children(&mut node.walk())
        .any(|child| !child.is_extra() && !matches!(child.kind(), "return" | ";"))
}

fn removable_statement(node: Node<'_>) -> bool {
    match node.kind() {
        "expression_statement" => !contains_syntax(node, &["assignment_expression", "out"]),
        "yield_statement" => true,
        "return_statement" if return_has_value(node) => false,
        "return_statement"
            if ancestors(node)
                .find(|parent| parent.kind() == "if_statement")
                .and_then(|parent| parent.child_by_field_name("condition"))
                .is_some_and(|condition| contains_syntax(condition, &["declaration_pattern"])) =>
        {
            false
        }
        "return_statement" | "break_statement" | "continue_statement" | "goto_statement"
        | "throw_statement" => !ancestors(node).any(|parent| parent.kind() == "switch_section"),
        _ => false,
    }
}

fn removable_block(node: Node<'_>, source: &str) -> bool {
    if first_syntax_child(node).is_none()
        || node.parent().is_some_and(|parent| {
            parent.kind() == "while_statement"
                && parent
                    .child_by_field_name("condition")
                    .is_some_and(|condition| &source[condition.byte_range()] == "true")
        })
    {
        return false;
    }
    for parent in ancestors(node) {
        match parent.kind() {
            "local_function_statement" => break,
            "switch_section" => return false,
            "constructor_declaration"
                if parent
                    .parent()
                    .and_then(|list| list.parent())
                    .is_some_and(|owner| owner.kind() == "struct_declaration") =>
            {
                let mut cursor = node.walk();
                return !node.named_children(&mut cursor).any(|child| {
                    child.kind() == "expression_statement"
                        && first_syntax_child(child)
                            .is_some_and(|expression| expression.kind() == "assignment_expression")
                });
            }
            _ => {}
        }
    }
    true
}

fn bare_type_test(node: Node<'_>) -> bool {
    node.child_by_field_name("pattern")
        .filter(|pattern| pattern.kind() == "constant_pattern")
        .and_then(first_syntax_child)
        .is_some_and(|name| matches!(name.kind(), "identifier" | "member_access_expression"))
}

fn negatable_condition(mut node: Node<'_>) -> bool {
    if !node.parent().is_some_and(|parent| {
        matches!(parent.kind(), "if_statement" | "while_statement")
            && parent.child_by_field_name("condition") == Some(node)
    }) {
        return false;
    }
    if node.kind() == "is_pattern_expression" {
        if bare_type_test(node) {
            return true;
        }
        // The grammar can absorb the remainder of a condition into a
        // constant pattern, e.g. "x is null && flag". Roslyn treats that
        // as a binary condition. Parenthesized pattern expressions stop
        // the check because their operators are genuinely inside the pattern.
        let Some(mut pattern) = node.child_by_field_name("pattern") else {
            return false;
        };
        while matches!(pattern.kind(), "negated_pattern" | "constant_pattern") {
            let Some(inner) = first_syntax_child(pattern) else {
                return false;
            };
            pattern = inner;
        }
        return pattern.kind() == "binary_expression"
            && pattern
                .child_by_field_name("operator")
                .is_some_and(|operator| matches!(operator.kind(), "&&" | "||"));
    }
    while node.kind() == "parenthesized_expression" {
        let Some(inner) = first_syntax_child(node) else {
            return false;
        };
        node = inner;
    }
    !matches!(
        (
            node.kind(),
            node.child_by_field_name("operator")
                .or_else(|| node.child(0))
                .map(|token| token.kind())
        ),
        ("binary_expression", Some("==" | "!=")) | ("prefix_unary_expression", Some("!"))
    )
}

// Stryker's LINQ mutator matches member names syntactically, including
// properties and user-defined members. Compilation determines viability.
fn linq_replacement(member: &str) -> Option<&'static str> {
    Some(match member.trim_start_matches('@') {
        "FirstOrDefault" | "Last" => "First",
        "First" => "FirstOrDefault",
        "Single" => "SingleOrDefault",
        "SingleOrDefault" => "Single",
        "All" => "Any",
        "Any" => "All",
        "Skip" => "Take",
        "Take" => "Skip",
        "SkipWhile" => "TakeWhile",
        "TakeWhile" => "SkipWhile",
        "Min" | "Sum" => "Max",
        "Max" | "Average" => "Min",
        "Count" => "Sum",
        "OrderBy" => "OrderByDescending",
        "OrderByDescending" => "OrderBy",
        "ThenBy" => "ThenByDescending",
        "ThenByDescending" => "ThenBy",
        "Reverse" => "AsEnumerable",
        "AsEnumerable" => "Reverse",
        "Union" => "Intersect",
        "Intersect" => "Union",
        "Concat" => "Except",
        "Except" => "Concat",
        "MinBy" => "MaxBy",
        "MaxBy" => "MinBy",
        "SkipLast" => "TakeLast",
        "TakeLast" => "SkipLast",
        "Order" => "OrderDescending",
        "OrderDescending" => "Order",
        "UnionBy" => "IntersectBy",
        "IntersectBy" => "UnionBy",
        "Append" => "Prepend",
        "Prepend" => "Append",
        _ => return None,
    })
}

fn linq_edit(node: Node<'_>, source: &str) -> Option<(Range<usize>, &'static str)> {
    let name = node.child_by_field_name("name")?;
    let identifier = if name.kind() == "generic_name" {
        first_syntax_child(name)?
    } else {
        name
    };
    let replacement = linq_replacement(&source[identifier.byte_range()])?;
    if matches!(
        replacement,
        "All"
            | "SkipWhile"
            | "TakeWhile"
            | "OrderBy"
            | "OrderByDescending"
            | "ThenBy"
            | "ThenByDescending"
            | "Union"
            | "Intersect"
            | "SkipLast"
            | "TakeLast"
            | "MaxBy"
            | "MinBy"
            | "IntersectBy"
            | "UnionBy"
            | "Append"
            | "Prepend"
    ) && node.parent().is_some_and(|parent| {
        matches!(
            parent.kind(),
            "member_access_expression" | "member_binding_expression"
        )
    }) && ancestors(node)
        .find(|parent| {
            !matches!(
                parent.kind(),
                "member_access_expression"
                    | "member_binding_expression"
                    | "conditional_access_expression"
            )
        })
        .filter(|parent| parent.kind() == "invocation_expression")
        .and_then(|invocation| invocation.child_by_field_name("arguments"))
        .is_some_and(|arguments| first_syntax_child(arguments).is_none())
    {
        return None;
    }
    Some((name.byte_range(), replacement))
}

fn conditional_branches<'a>(node: Node<'_>, source: &'a str) -> Option<(&'a str, &'a str)> {
    let condition = node.child_by_field_name("condition")?;
    if contains_syntax(condition, &["declaration_pattern"]) {
        return None;
    }
    let consequence = node.child_by_field_name("consequence")?;
    let alternative = node.child_by_field_name("alternative")?;
    let colon = node
        .children(&mut node.walk())
        .find(|child| child.kind() == ":")?;
    // Preserve the consequence token's same-line trailing trivia, including
    // a line break, and discard indentation attached to the original colon.
    let trailing = &source[consequence.end_byte()..colon.start_byte()];
    let trailing_end = trailing.find(['\n', '\r']).map_or(trailing.len(), |index| {
        index
            + if trailing[index..].starts_with("\r\n") {
                2
            } else {
                1
            }
    });
    let after_colon = &source[colon.end_byte()..alternative.start_byte()];
    let alternative_start = after_colon
        .rfind(['\n', '\r'])
        .map_or(alternative.start_byte(), |index| {
            colon.end_byte() + index + 1
        });
    Some((
        &source[consequence.start_byte()..consequence.end_byte() + trailing_end],
        &source[alternative_start..alternative.end_byte()],
    ))
}

// A guarded method body can fall through even when the original ends in
// a value return. Match the emitted block scaffolding for ordinary methods.
// A direct return from an explicitly Boolean method has no overload resolution,
// contextual conversions, or constant-expression requirements.
fn can_switch_boolean_return(node: Node<'_>, source: &str) -> bool {
    if !node
        .parent()
        .is_some_and(|parent| parent.kind() == "return_statement")
    {
        return false;
    }
    ancestors(node)
        .find(|parent| {
            matches!(
                parent.kind(),
                "method_declaration"
                    | "local_function_statement"
                    | "lambda_expression"
                    | "anonymous_method_expression"
                    | "accessor_declaration"
            )
        })
        .filter(|method| method.kind() == "method_declaration")
        .and_then(|method| method.child_by_field_name("returns"))
        .is_some_and(|returns| &source[returns.byte_range()] == "bool")
}

fn needs_block_epilogue(block: Node<'_>, source: &str) -> bool {
    let Some(method) = block
        .parent()
        .filter(|node| node.kind() == "method_declaration")
    else {
        return false;
    };
    let Some(returns) = method.child_by_field_name("returns") else {
        return false;
    };
    if returns.kind() == "ref_type"
        || &source[returns.byte_range()] == "void"
        || method
            .named_children(&mut method.walk())
            .any(|node| node.kind() == "modifier" && &source[node.byte_range()] == "async")
    {
        return false;
    }
    block
        .named_children(&mut block.walk())
        .filter(|node| !node.is_extra())
        .last()
        .is_some_and(|node| node.kind() == "return_statement" && return_has_value(node))
}

fn statement_switch(node: Node<'_>, source: &str, replacement: &str) -> Option<SwitchRange> {
    let kind = match (node.kind(), node.parent()?.kind(), replacement) {
        ("block", "constructor_declaration", "{}") => SwitchKind::Constructor,
        ("block", "method_declaration", "{}")
            if needs_block_epilogue(node, source)
                && node
                    .named_children(&mut node.walk())
                    .filter(|child| !child.is_extra())
                    .count()
                    == 1 =>
        {
            SwitchKind::ReturnDefault
        }
        ("expression_statement", "block", ";")
            if first_syntax_child(node)
                .is_some_and(|expression| expression.kind() == "invocation_expression")
                && !contains_syntax(
                    node,
                    &[
                        "lambda_expression",
                        "anonymous_method_expression",
                        "declaration_pattern",
                        "declaration_expression",
                        "out",
                    ],
                ) =>
        {
            SwitchKind::Statement
        }
        _ => return None,
    };
    Some(SwitchRange {
        expression: node.byte_range(),
        kind,
    })
}

// Copy the complete call so overload resolution and caller-argument
// expressions see the same literal as in a fresh source rewrite.
fn literal_argument_switch(node: Node<'_>, source: &str) -> Option<SwitchRange> {
    let argument = node.parent().filter(|parent| parent.kind() == "argument")?;
    let list = argument
        .parent()
        .filter(|parent| parent.kind() == "argument_list")?;
    let invocation = list
        .parent()
        .filter(|parent| parent.kind() == "invocation_expression")?;
    let statement = invocation
        .parent()
        .filter(|parent| parent.kind() == "expression_statement")?;
    let text = &source[statement.byte_range()];
    if text.contains(['\r', '\n', '\u{85}', '\u{2028}', '\u{2029}'])
        || text.contains("//")
        || text.contains("/*")
    {
        return None;
    }
    statement_switch(statement, source, ";")
}

fn string_member<'a>(node: Node<'_>, source: &'a str) -> Option<&'a str> {
    let receiver = node.child_by_field_name("expression")?;
    if receiver.kind() != "predefined_type" || &source[receiver.byte_range()] != "string" {
        return None;
    }
    let name = node.child_by_field_name("name")?;
    Some(source[name.byte_range()].trim_start_matches('@'))
}

pub(super) fn stryker_edits<'a>(node: Node<'_>, source: &'a str, edits: &mut Vec<Edit<'a>>) {
    let text = |node: Node<'_>| &source[node.byte_range()];
    let mut add = |range, replacement: Cow<'a, str>| {
        let switch = if node.kind() == "boolean_literal" && can_switch_boolean_return(node, source)
            || node.kind() == "string_literal"
                && node.parent().is_some_and(|parent| {
                    parent.kind() == "arrow_expression_clause"
                        && parent
                            .parent()
                            .and_then(|member| member.child_by_field_name("type"))
                            .is_some_and(|kind| &source[kind.byte_range()] == "string")
                }) {
            Some(super::SwitchRange {
                expression: node.byte_range(),
                kind: SwitchKind::Expression,
            })
        } else {
            let outer = if node.kind() == "prefix_unary_expression" {
                node.parent()
            } else {
                Some(node)
            };
            outer
                .filter(|condition| {
                    condition.parent().is_some_and(|parent| {
                        parent.kind() == "if_statement"
                            && parent.child_by_field_name("condition") == Some(*condition)
                    })
                })
                .and_then(|condition| super::switch_range(condition, source))
        };
        edits.push(Edit {
            switch: switch
                .or_else(|| statement_switch(node, source, &replacement))
                .or_else(|| {
                    (node.kind() == "string_literal")
                        .then(|| literal_argument_switch(node, source))
                        .flatten()
                }),
            block: node.kind() == "block",
            block_epilogue: node.kind() == "block" && needs_block_epilogue(node, source),
            range,
            replacement,
        })
    };
    if negatable_condition(node) {
        add(node.byte_range(), Cow::Owned(format!("!({})", text(node))));
    }

    let replacement = match node.kind() {
        "binary_expression"
            if node
                .child_by_field_name("operator")
                .is_some_and(|op| op.kind() == "??") =>
        {
            if let Some(right) = node.child_by_field_name("right") {
                if right.kind() != "throw_expression" {
                    add(node.byte_range(), Cow::Borrowed(text(right)));
                }
                // The other alternatives require Roslyn nullable-flow facts.
                if right.kind() == "collection_expression" {
                    if let Some(left) = node.child_by_field_name("left") {
                        add(node.byte_range(), Cow::Borrowed(text(left)));
                    }
                }
            }
            return;
        }
        "assignment_expression" => {
            let Some(operator) = node.child_by_field_name("operator") else {
                return;
            };
            let alternatives: &[&str] = match operator.kind() {
                "+=" if ["left", "right"]
                    .iter()
                    .any(|side| node.child_by_field_name(side).is_some_and(is_string)) =>
                {
                    &[]
                }
                "+=" => &["-="],
                "-=" => &["+="],
                "*=" => &["/="],
                "/=" | "%=" => &["*="],
                "&=" => &["|=", "^="],
                "|=" => &["&=", "^="],
                "^=" => &["|=", "&="],
                "<<=" => &[">>=", ">>>="],
                ">>=" => &["<<=", ">>>="],
                ">>>=" => &["<<=", ">>="],
                "??=" => &["="],
                _ => &[],
            };
            for &replacement in alternatives {
                add(operator.byte_range(), Cow::Borrowed(replacement));
            }
            return;
        }
        "binary_expression"
            if node
                .child_by_field_name("operator")
                .is_some_and(|op| op.kind() == "^") =>
        {
            add(node.byte_range(), Cow::Owned(format!("~({})", text(node))));
            return;
        }
        "relational_pattern" => {
            if let Some(operator) = node.child(0) {
                for &replacement in replacements(operator.kind()) {
                    add(operator.byte_range(), Cow::Borrowed(replacement));
                }
            }
            return;
        }
        "array_creation_expression" | "stackalloc_expression" => {
            if let Some(initializer) = node.named_children(&mut node.walk()).find(|child| {
                child.kind() == "initializer_expression" && first_syntax_child(*child).is_some()
            }) {
                add(initializer.byte_range(), Cow::Borrowed("{}"));
            }
            return;
        }
        "conditional_expression" => {
            if let Some((consequence, alternative)) = conditional_branches(node, source) {
                for value in ["true", "false"] {
                    add(
                        node.byte_range(),
                        Cow::Owned(format!("({value}?{consequence}:{alternative})")),
                    );
                }
            }
            return;
        }
        "member_access_expression" | "member_binding_expression" => {
            if string_member(node, source) == Some("Empty") {
                add(node.byte_range(), Cow::Borrowed("\"Stryker was here!\""));
            }
            if let Some((range, replacement)) = linq_edit(node, source) {
                add(range, Cow::Borrowed(replacement));
            }
            return;
        }
        "invocation_expression" => {
            let Some(name @ ("IsNullOrEmpty" | "IsNullOrWhiteSpace")) = node
                .child_by_field_name("function")
                .and_then(|function| string_member(function, source))
            else {
                return;
            };
            let Some(argument) = node
                .child_by_field_name("arguments")
                .and_then(first_syntax_child)
                .and_then(|argument| {
                    let name = argument.child_by_field_name("name");
                    argument
                        .named_children(&mut argument.walk())
                        .find(|child| !child.is_extra() && Some(*child) != name)
                })
            else {
                return;
            };
            // The replacement is re-parsed on fresh builds. Keep compound
            // operands grouped when attaching a comparison or member access.
            let operand = match argument.kind() {
                "identifier"
                | "member_access_expression"
                | "invocation_expression"
                | "element_access_expression"
                | "parenthesized_expression"
                | "string_literal"
                | "verbatim_string_literal"
                | "raw_string_literal" => Cow::Borrowed(text(argument)),
                _ => Cow::Owned(format!("({})", text(argument))),
            };
            for right in ["null", "\"\""] {
                add(
                    node.byte_range(),
                    Cow::Owned(format!("({operand}!={right})")),
                );
            }
            if name == "IsNullOrWhiteSpace" {
                add(
                    node.byte_range(),
                    Cow::Owned(format!("({operand}.Trim()!=\"\")")),
                );
            }
            return;
        }
        "object_creation_expression" => {
            if let Some(initializer) = node
                .child_by_field_name("initializer")
                .filter(|initializer| first_syntax_child(*initializer).is_some())
            {
                add(initializer.byte_range(), Cow::Borrowed("{}"));
            }
            return;
        }
        "block" if removable_block(node, source) => "{}",
        "boolean_literal" => match text(node) {
            "true" => "false",
            _ => "true",
        },
        "string_literal" | "verbatim_string_literal" | "raw_string_literal" => {
            let literal = text(node);
            if literal.ends_with("u8")
                || literal.ends_with("U8")
                || node
                    .parent()
                    .and_then(|parent| parent.parent())
                    .filter(|parent| parent.kind() == "argument_list")
                    .and_then(|list| list.parent())
                    .filter(|expression| expression.kind() == "object_creation_expression")
                    .and_then(|creation| creation.child_by_field_name("type"))
                    .is_some_and(|kind| {
                        matches!(
                            text(kind),
                            "Regex"
                                | "System.Text.RegularExpressions.Regex"
                                | "Guid"
                                | "System.Guid"
                        )
                    })
            {
                return;
            }
            if matches!(literal, "\"\"" | "@\"\"")
                || node.kind() == "raw_string_literal" && literal.trim_matches('"').is_empty()
            {
                "\"Stryker was here!\""
            } else {
                "\"\""
            }
        }
        "interpolated_string_expression" if node.child_count() > 3 => "$\"\"",
        "is_pattern_expression" if bare_type_test(node) => return,
        "is_pattern_expression" => {
            let Some(pattern) = node.child_by_field_name("pattern") else {
                return;
            };
            let prefix = &source[node.start_byte()..pattern.start_byte()];
            let replacement = if pattern.kind() == "negated_pattern" {
                let Some(inner) = first_syntax_child(pattern) else {
                    return;
                };
                format!("{prefix}{}", text(inner))
            } else {
                format!("{prefix}not {}", text(pattern))
            };
            edits.push(Edit {
                switch: None,
                block: false,
                block_epilogue: false,
                range: node.byte_range(),
                replacement: Cow::Owned(replacement),
            });
            return;
        }
        "prefix_unary_expression" | "postfix_unary_expression" => {
            let Some(operand) = first_syntax_child(node) else {
                return;
            };
            let operator = if node.kind() == "prefix_unary_expression" {
                node.child(0)
            } else {
                node.children(&mut node.walk()).last()
            };
            let Some(operator) = operator else {
                return;
            };
            let replacement = match operator.kind() {
                "!" | "~" if node.kind() == "prefix_unary_expression" => {
                    add(node.byte_range(), Cow::Borrowed(text(operand)));
                    return;
                }
                "-" => "+",
                "+" => "-",
                "++" => "--",
                "--" => "++",
                _ => return,
            };
            add(operator.byte_range(), Cow::Borrowed(replacement));
            return;
        }
        _ if removable_statement(node) => ";",
        _ => return,
    };
    add(node.byte_range(), Cow::Borrowed(replacement));
}

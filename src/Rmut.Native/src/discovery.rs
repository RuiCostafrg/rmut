use sha2::{Digest, Sha256};
use std::borrow::Cow;
use std::fmt::Write as _;
use std::io;
use std::ops::Range;
use tree_sitter::{Node, Parser};

pub struct Mutation<'a> {
    pub id: String,
    pub line: usize,
    pub original: &'a str,
    pub replacement: Cow<'a, str>,
    pub offset: usize,
    block: bool,
    block_epilogue: String,
    pub repair_may_change_reference: bool,
    pattern_statement: Option<(Range<usize>, Range<usize>)>,
    terminal_throw: bool,
    pub preserves_assignment_on_removal: bool,
    start: usize,
    end: usize,
    switch: Option<Switch>,
}

#[derive(Clone)]
enum Switch {
    Expression(Range<usize>),
    IfCondition(Range<usize>),
    ExceptionCreation(Range<usize>),
    SkipStatement,
    SkipBlock,
}

impl Mutation<'_> {
    pub fn contains(&self, other: &Self) -> bool {
        self.start <= other.start && other.end <= self.end && self.id != other.id
    }

    pub fn is_block(&self) -> bool {
        self.block
    }

    pub fn repair_missing_return(&self, source: &str) -> Option<String> {
        let replacement = if self.block && self.block_epilogue == " return default;" {
            "{ return default; }"
        } else if self.terminal_throw {
            "return default;"
        } else {
            return None;
        };
        Some(format!(
            "{}{replacement}{}",
            &source[..self.start],
            &source[self.end..]
        ))
    }

    pub fn apply(&self, source: &str) -> String {
        let left = &source[..self.start];
        let right = &source[self.end..];
        let replacement = self.replacement.as_ref();
        let before = token_separator(left, replacement);
        let after = token_separator(replacement, right);
        format!("{left}{before}{replacement}{after}{right}")
    }
}

pub fn instrument_blocks(source: &str, blocks: &[&Mutation<'_>], selector: &str) -> String {
    // Add a guard around each original block. Descendant blocks remain in the
    // original branch and can be probed in the same compilation.
    let mut insertions = Vec::with_capacity(blocks.len() * 2);
    for block in blocks {
        insertions.push((
            block.start,
            format!(
            "{{ if (global::System.Environment.GetEnvironmentVariable(\"{selector}\") != \"{}\") ",
            block.id
        ),
        ));
        insertions.push((block.end, format!("{} }}", block.block_epilogue)));
    }
    insertions.sort_by_key(|(offset, _)| *offset);
    let mut previous = 0;
    let mut instrumented = String::new();
    for (offset, text) in insertions {
        instrumented.push_str(&source[previous..offset]);
        instrumented.push_str(&text);
        previous = offset;
    }
    instrumented.push_str(&source[previous..]);
    instrumented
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

// A same-type comparison operator can bind directly to a declared
// CompareTo overload whose identity conversion and int result are known.
fn comparison_operator_switch(
    node: Node<'_>,
    operator: Node<'_>,
    source: &str,
) -> Option<Range<usize>> {
    let text = |node: Node<'_>| &source[node.byte_range()];
    if text(operator.child_by_field_name("type")?) != "bool"
        || !matches!(
            text(node.child_by_field_name("operator")?),
            "<" | "<=" | ">" | ">="
        )
    {
        return None;
    }
    let right = node.child_by_field_name("right")?;
    if right.kind() != "integer_literal" || text(right).parse::<i32>().is_err() {
        return None;
    }
    let call = node.child_by_field_name("left")?;
    let access = call.child_by_field_name("function")?;
    if call.kind() != "invocation_expression"
        || access.kind() != "member_access_expression"
        || text(access.child_by_field_name("name")?) != "CompareTo"
    {
        return None;
    }
    let members = operator
        .parent()
        .filter(|parent| parent.kind() == "declaration_list")?;
    let owner = members
        .parent()
        .filter(|parent| parent.kind() == "class_declaration")?;
    let compact = |text: &str| {
        text.chars()
            .filter(|character| !character.is_whitespace())
            .collect::<String>()
    };
    let owner_name = text(owner.child_by_field_name("name")?);
    let owner_parameters = owner
        .named_children(&mut owner.walk())
        .find(|child| child.kind() == "type_parameter_list")
        .map(text)
        .unwrap_or_default();
    let owner_type = compact(&format!("{owner_name}{owner_parameters}"));
    let parameters = operator.child_by_field_name("parameters")?;
    let parameters: Vec<_> = parameters
        .named_children(&mut parameters.walk())
        .filter(|child| !child.is_extra())
        .collect();
    let [left, right] = parameters.as_slice() else {
        return None;
    };
    let same_type = |parameter: Node<'_>| {
        parameter.kind() == "parameter"
            && parameter
                .child_by_field_name("type")
                .is_some_and(|kind| compact(text(kind)) == owner_type)
            && !parameter
                .named_children(&mut parameter.walk())
                .any(|child| child.kind() == "modifier")
    };
    if !same_type(*left)
        || !same_type(*right)
        || text(access.child_by_field_name("expression")?)
            != text(left.child_by_field_name("name")?)
    {
        return None;
    }
    let arguments = call.child_by_field_name("arguments")?;
    let arguments: Vec<_> = arguments
        .named_children(&mut arguments.walk())
        .filter(|child| !child.is_extra())
        .collect();
    let [argument] = arguments.as_slice() else {
        return None;
    };
    if text(*argument) != text(right.child_by_field_name("name")?) {
        return None;
    }

    let mut member_cursor = members.walk();
    let mut matching = members.named_children(&mut member_cursor).filter(|member| {
        if member.kind() != "method_declaration"
            || member.child_by_field_name("name").map(text) != Some("CompareTo")
            || member.child_by_field_name("type_parameters").is_some()
        {
            return false;
        }
        let Some(parameters) = member.child_by_field_name("parameters") else {
            return false;
        };
        let parameters: Vec<_> = parameters
            .named_children(&mut parameters.walk())
            .filter(|child| !child.is_extra())
            .collect();
        matches!(parameters.as_slice(), [parameter] if same_type(*parameter))
    });
    let candidate = matching.next()?;
    (matching.next().is_none()
        && candidate.child_by_field_name("returns").map(text) == Some("int")
        && !candidate
            .named_children(&mut candidate.walk())
            .any(|child| child.kind() == "modifier" && text(child) == "static"))
    .then(|| node.byte_range())
}

fn is_single_line_expression(expression: &str) -> bool {
    !expression.contains(['\r', '\n', '\u{85}', '\u{2028}', '\u{2029}'])
        && !expression.contains("//")
        && !expression.contains("/*")
}

// Duplicate the entire condition so the edited token retains its precedence
// relative to the surrounding operators. Bindings and assignments can affect
// flow outside the condition, and callbacks can contain their own switches.
fn if_condition_switch(node: Node<'_>, source: &str) -> Option<Switch> {
    let statement = ancestors(node).find(|parent| parent.kind() == "if_statement")?;
    let condition = statement.child_by_field_name("condition")?;
    let range = condition.byte_range();
    if node.start_byte() < range.start || node.end_byte() > range.end {
        return None;
    }
    let unsafe_syntax = [
        "anonymous_method_expression",
        "assignment_expression",
        "declaration_expression",
        "declaration_pattern",
        "lambda_expression",
        "list_pattern",
        "out",
        "recursive_pattern",
        "ref",
        "switch_expression",
        "var_pattern",
    ];
    (is_single_line_expression(&source[range.clone()])
        && !contains_syntax(condition, &unsafe_syntax))
    .then_some(Switch::IfCondition(range))
}

// Restrict arrow-body switching to whole expressions with built-in integer
// operands. Other contexts can depend on constant folding or contextual typing.
fn switch_range(node: Node<'_>, source: &str) -> Option<Range<usize>> {
    let arrow = node
        .parent()
        .filter(|parent| parent.kind() == "arrow_expression_clause")?;
    let method = arrow.parent()?;
    let text = |node: Node<'_>| &source[node.byte_range()];
    if !is_single_line_expression(text(node)) {
        return None;
    }
    if method.kind() == "operator_declaration" {
        return comparison_operator_switch(node, method, source);
    }
    if method.kind() != "method_declaration"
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
    let mut block_ends = Vec::new();
    // Group alternatives for the same expression into one conditional chain
    // so only the selected alternative runs.
    let switchable: Vec<_> = mutations
        .iter()
        .filter(|mutant| mutant.can_switch())
        .collect();
    for alternatives in switchable.chunk_by(|a, b| match (&a.switch, &b.switch) {
        (Some(Switch::IfCondition(left)), Some(Switch::IfCondition(right))) => left == right,
        _ => a.start == b.start,
    }) {
        let first = alternatives[0];
        while let Some(&block_end) = block_ends.last() {
            if block_end > first.start {
                break;
            }
            instrumented.push_str(&source[end..block_end]);
            instrumented.push_str(" }");
            end = block_end;
            block_ends.pop();
        }
        let range = match &first.switch {
            Some(
                Switch::Expression(range)
                | Switch::IfCondition(range)
                | Switch::ExceptionCreation(range),
            ) => range,
            Some(kind @ (Switch::SkipStatement | Switch::SkipBlock)) => {
                instrumented.push_str(&source[end..first.start]);
                // Braces preserve the original else binding and lexical scope.
                write!(
                    instrumented,
                    "{{ if (global::System.Environment.GetEnvironmentVariable(\"{selector}\") != \"{}\") ",
                    first.id,
                )
                .expect("writing to a String cannot fail");
                if matches!(kind, Switch::SkipBlock) {
                    block_ends.push(first.end);
                    end = first.start;
                } else {
                    instrumented.push_str(&source[first.start..first.end]);
                    instrumented.push_str(" }");
                    end = first.end;
                }
                continue;
            }
            None => continue,
        };
        let condition = matches!(first.switch, Some(Switch::IfCondition(_)));
        // A ternary condition performs the same contextual boolean conversion
        // as an if condition, including user-defined truth operators.
        let branch_end = if condition { ") ? true : false)" } else { ")" };
        let branch_start = if condition { "((" } else { "(" };
        instrumented.push_str(&source[end..range.start]);
        instrumented.push('(');
        for mutant in alternatives {
            let left = &source[range.start..mutant.start];
            let right = &source[mutant.end..range.end];
            let replacement = mutant.replacement.as_ref();
            let before = token_separator(left, replacement);
            let after = token_separator(replacement, right);
            write!(
                instrumented,
                "(global::System.Environment.GetEnvironmentVariable(\"{selector}\") == \"{}\") ? {branch_start}{left}{before}{replacement}{after}{right}{branch_end} : ",
                mutant.id
            )
            .expect("writing to a String cannot fail");
        }
        instrumented.push_str(branch_start);
        instrumented.push_str(&source[range.clone()]);
        instrumented.push_str(branch_end);
        instrumented.push(')');
        end = range.end;
    }
    if instrumented.is_empty() {
        return None;
    }
    for block_end in block_ends.into_iter().rev() {
        instrumented.push_str(&source[end..block_end]);
        instrumented.push_str(" }");
        end = block_end;
    }
    instrumented.push_str(&source[end..]);
    Some(instrumented)
}

impl Mutation<'_> {
    pub fn needs_isolated_compile(&self) -> bool {
        // Whole-condition negations can affect flow analysis outside the
        // condition. Validate the exact edit before accepting a switched run.
        match &self.switch {
            Some(Switch::ExceptionCreation(_)) => true,
            Some(Switch::IfCondition(range)) => self.start == range.start && self.end == range.end,
            _ => false,
        }
    }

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
    pub message_shape: Option<String>,
}

pub fn discover<'a>(
    parser: &mut Parser,
    path: &str,
    source: &'a str,
    stryker: bool,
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
    let mut can_instrument = true;
    let audit = cfg!(test) || std::env::var("RMUT_CLASSIFICATION_AUDIT").as_deref() == Ok("1");
    let mut message_ranges = Vec::new();
    let mut excluded_end = 0;
    'walk: loop {
        let node = cursor.node();
        if audit
            && node.kind() == "string_content"
            && node.parent().is_some_and(|parent| {
                parent.kind() == "interpolated_string_expression"
                    && exception_creation(parent, source).is_some()
            })
        {
            message_ranges.push(node.byte_range());
        }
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
        if stryker && node.start_byte() >= excluded_end && skip_stryker_subtree(node, source) {
            excluded_end = node.end_byte();
        }
        let included = node.start_byte() >= excluded_end;
        if included && node.kind() == "binary_expression" {
            if let Some(operator) = node
                .child_by_field_name("operator")
                .filter(|op| !op.is_missing())
            {
                let token = &source[operator.byte_range()];
                let alternatives = if stryker {
                    match token {
                        "&" => &["|"][..],
                        "|" => &["&"][..],
                        "+" if ["left", "right"]
                            .into_iter()
                            .any(|side| node.child_by_field_name(side).is_some_and(is_string)) =>
                        {
                            &[]
                        }
                        _ => replacements(token),
                    }
                } else {
                    replacements(token)
                };
                if !alternatives.is_empty() {
                    let switch = switch_range(node, source)
                        .map(Switch::Expression)
                        .or_else(|| if_condition_switch(node, source));
                    for &replacement in alternatives {
                        edits.push(Edit {
                            block: false,
                            block_epilogue: String::new(),
                            repair_may_change_reference: false,
                            pattern_statement: None,
                            terminal_throw: false,
                            preserves_assignment_on_removal: false,
                            range: operator.byte_range(),
                            replacement: Cow::Borrowed(replacement),
                            switch: switch.clone(),
                        });
                    }
                }
            }
        }
        if stryker && included {
            stryker_edits(node, source, &mut edits);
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
            |Edit {
                 block,
                 block_epilogue,
                 repair_may_change_reference,
                 pattern_statement,
                 terminal_throw,
                 preserves_assignment_on_removal,
                 range,
                 replacement,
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
                Mutation {
                    id: format!("{:X}", Sha256::digest(identity.as_bytes())),
                    line,
                    original,
                    replacement,
                    offset,
                    block,
                    block_epilogue,
                    repair_may_change_reference,
                    pattern_statement,
                    terminal_throw,
                    preserves_assignment_on_removal,
                    start: range.start,
                    end: range.end,
                    switch,
                }
            },
        )
        .collect();
    Ok(Discovery {
        message_shape: message_shape(source, &message_ranges),
        mutations,
        can_instrument,
    })
}

struct Edit<'a> {
    block: bool,
    repair_may_change_reference: bool,
    block_epilogue: String,
    pattern_statement: Option<(Range<usize>, Range<usize>)>,
    terminal_throw: bool,
    pub preserves_assignment_on_removal: bool,
    range: Range<usize>,
    replacement: Cow<'a, str>,
    switch: Option<Switch>,
}

fn skip_stryker_subtree(node: Node<'_>, source: &str) -> bool {
    match node.kind() {
        "attribute_list" | "parameter_list" | "enum_member_declaration" | "using_directive" => true,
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

fn is_string(node: Node<'_>) -> bool {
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

fn removable_statement(node: Node<'_>) -> bool {
    match node.kind() {
        "expression_statement" => !contains_syntax(node, &["assignment_expression", "out"]),
        "yield_statement" => true,
        "return_statement" if first_syntax_child(node).is_some() => false,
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

fn negatable_condition(mut node: Node<'_>) -> bool {
    if !node.parent().is_some_and(|parent| {
        matches!(parent.kind(), "if_statement" | "while_statement")
            && parent.child_by_field_name("condition") == Some(node)
    }) {
        return false;
    }
    if node.kind() == "is_pattern_expression" {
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
    Some((
        &source[consequence.start_byte()..consequence.end_byte() + trailing_end],
        &source[alternative.byte_range()],
    ))
}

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

// Reconstruct the missing exit for guarded method bodies. Other callable
// forms remain diagnostic-only until their return context is available.
fn block_epilogue(block: Node<'_>, source: &str) -> String {
    let Some(method) = block.parent().filter(|node| {
        matches!(
            node.kind(),
            "method_declaration"
                | "local_function_statement"
                | "operator_declaration"
                | "lambda_expression"
        )
    }) else {
        return String::new();
    };
    let returns = method
        .child_by_field_name("returns")
        .or_else(|| method.child_by_field_name("type"));
    if returns.is_some_and(|node| node.kind() == "ref_type")
        || method
            .named_children(&mut method.walk())
            .any(|node| node.kind() == "modifier" && &source[node.byte_range()] == "async")
    {
        return String::new();
    }
    let mut output = String::new();
    if let Some(parameters) = method.child_by_field_name("parameters") {
        for parameter in parameters.named_children(&mut parameters.walk()) {
            if parameter
                .named_children(&mut parameter.walk())
                .any(|node| node.kind() == "modifier" && &source[node.byte_range()] == "out")
            {
                if let Some(name) = parameter.child_by_field_name("name") {
                    write!(output, " {} = default;", &source[name.byte_range()]).unwrap();
                }
            }
        }
    }
    let returns_value = returns.map_or_else(
        || {
            block
                .named_children(&mut block.walk())
                .filter(|node| !node.is_extra())
                .last()
                .is_some_and(|node| {
                    node.kind() == "return_statement" && first_syntax_child(node).is_some()
                })
        },
        |node| &source[node.byte_range()] != "void",
    );
    if returns_value
        && !contains_syntax(block, &["yield_statement"])
        && contains_syntax(block, &["return_statement"])
    {
        output.push_str(" return default;");
    }
    output
}

pub fn mixed_binary_probes(
    parser: &mut Parser,
    source: &str,
    mutations: &[Mutation<'_>],
    selector: &str,
) -> Vec<(usize, usize, String)> {
    let Some(tree) = parser.parse(source, None) else {
        return Vec::new();
    };
    let mut groups = Vec::new();
    for (child_index, child) in mutations.iter().enumerate() {
        if linq_replacement(child.original) != Some(child.replacement.as_ref()) {
            continue;
        }
        let Some(member) = tree
            .root_node()
            .descendant_for_byte_range(child.start, child.end)
            .and_then(|name| name.parent())
            .filter(|node| node.kind() == "member_access_expression")
        else {
            continue;
        };
        let Some(binary) = member
            .parent()
            .filter(|node| node.kind() == "binary_expression")
        else {
            continue;
        };
        let Some(operator) = binary.child_by_field_name("operator") else {
            continue;
        };
        let Some((outer_index, outer)) = mutations.iter().enumerate().find(|(_, edit)| {
            edit.start == operator.start_byte() && edit.end == operator.end_byte()
        }) else {
            continue;
        };
        // The first operator selector wraps the original expression with its
        // nested operand mutations. Later alternatives wrap that selector.
        let original = &source[binary.byte_range()];
        let alternate = format!(
            "{}{}{}",
            &source[binary.start_byte()..outer.start],
            outer.replacement,
            &source[outer.end..binary.end_byte()]
        );
        let original_member = &source[member.byte_range()];
        let alternate_member = format!(
            "{}{}",
            &source[member.start_byte()..child.start],
            child.replacement
        );
        let guard = |id: &str| {
            format!("global::System.Environment.GetEnvironmentVariable(\"{selector}\") == \"{id}\"")
        };
        let operand = format!(
            "({} ? {alternate_member} : {original_member})",
            guard(&child.id)
        );
        let base = format!(
            "{}{operand}{}",
            &original[..member.start_byte() - binary.start_byte()],
            &source[member.end_byte()..binary.end_byte()]
        );
        groups.push((
            outer_index,
            child_index,
            format!(
                "{}({} ? {alternate} : {base}){}",
                &source[..binary.start_byte()],
                guard(&outer.id),
                &source[binary.end_byte()..]
            ),
        ));
    }
    groups
}

fn pattern_statement(node: Node<'_>) -> Option<(Range<usize>, Range<usize>)> {
    let pattern = node.child_by_field_name("pattern")?;
    if node.kind() != "is_pattern_expression" || !contains_syntax(pattern, &["declaration_pattern"])
    {
        return None;
    }
    let statement = node.parent()?;
    if statement.kind() != "if_statement"
        || statement.child_by_field_name("condition") != Some(node)
    {
        return None;
    }
    let block = statement
        .parent()
        .filter(|parent| parent.kind() == "block")?;
    let end = block
        .children(&mut block.walk())
        .find(|child| child.kind() == "}")?
        .start_byte();
    let method = ancestors(block).find(|parent| parent.kind() == "method_declaration")?;
    Some((statement.start_byte()..end, method.byte_range()))
}

/// Probe a declaration-pattern edit with block alternatives in its enclosing method.
/// Duplicate the remainder of the lexical block so both branches retain
/// the declaration and every later use in the same scope.
pub fn instrument_pattern_groups<'a>(
    source: &'a str,
    mutations: &'a [Mutation<'a>],
    selector: &'a str,
) -> impl Iterator<Item = (String, &'a str, String, String)> + 'a {
    mutations.iter().filter_map(move |pattern| {
        let (statement, method) = pattern.pattern_statement.as_ref()?;
        let blocks: Vec<_> = mutations.iter().filter(|block| {
            block.is_block() && block.start >= method.start && block.end <= method.end
                && (block.end <= statement.start || block.start >= statement.end
                    || (block.start < statement.start && block.end > statement.end))
        }).collect();
        if blocks.is_empty() { return None; }
        let mutated_statement = format!("{}{}{}", &source[statement.start..pattern.start],
            pattern.replacement, &source[pattern.end..statement.end]);
        let mixed = format!("{}{{ if (global::System.Environment.GetEnvironmentVariable(\"{selector}\") == \"{}\") {{ {mutated_statement} }} else {{ {} }} }}{}",
            &source[..statement.start], pattern.id, &source[statement.clone()], &source[statement.end..]);
        let growth = mixed.len() - source.len();
        let adjusted: Vec<_> = blocks.iter().map(|block| Mutation {
            id: block.id.clone(), line: block.line, original: block.original,
            replacement: Cow::Borrowed("{}"), offset: block.offset, block: true,
            block_epilogue: block.block_epilogue.clone(), repair_may_change_reference: false,
            pattern_statement: None, terminal_throw: false, preserves_assignment_on_removal: false,
            start: block.start + if block.start >= statement.end { growth } else { 0 },
            end: block.end + if block.end > statement.start { growth } else { 0 },
            switch: None,
        }).collect();
        let combined = instrument_blocks(&mixed, &adjusted.iter().collect::<Vec<_>>(), selector);
        let ids = blocks.iter().map(|block| block.id.as_str()).collect::<Vec<_>>().join(" ");
        Some((ids, pattern.id.as_str(), combined, mixed))
    })
}

// Null patterns yield bool without overload resolution. Keep the selector
// out of compound conditions, binding patterns, and expression contexts.
fn can_switch_null_condition(node: Node<'_>, pattern: Node<'_>, source: &str) -> bool {
    matches!(&source[pattern.byte_range()], "null" | "not null")
        && node
            .child_by_field_name("expression")
            .is_some_and(|operand| operand.kind() == "identifier")
        && node.parent().is_some_and(|parent| {
            matches!(
                parent.kind(),
                "if_statement" | "while_statement" | "do_statement"
            ) && parent.child_by_field_name("condition") == Some(node)
        })
}

fn can_skip_invocation(node: Node<'_>) -> bool {
    node.kind() == "expression_statement"
        && node.parent().is_some_and(|parent| matches!(parent.kind(), "block" | "if_statement"))
        && first_syntax_child(node).is_some_and(|expression| expression.kind() == "invocation_expression")
        // Nested callbacks can themselves contain switchable ranges. Bindings
        // in arguments can also affect definite assignment after the call.
        && !contains_syntax(node, &["lambda_expression", "anonymous_method_expression",
            "declaration_pattern", "declaration_expression", "out"])
}

fn can_skip_statement_block(node: Node<'_>, source: &str) -> bool {
    if node.kind() != "block"
        || contains_syntax(
            node,
            &[
                "out",
                "goto_statement",
                "labeled_statement",
                "yield_statement",
                "local_function_statement",
            ],
        )
    {
        return false;
    }

    let Some(parent) = node.parent() else {
        return false;
    };
    let has_assignment = contains_syntax(node, &["assignment_expression"]);
    match parent.kind() {
        "if_statement" if has_assignment => {
            // A terminal return prevents the assignments from establishing
            // definite assignment on a path that continues past the branch.
            !contains_syntax(node, &["break_statement", "continue_statement"])
                && node
                    .named_children(&mut node.walk())
                    .filter(|child| !child.is_extra())
                    .last()
                    .is_some_and(|child| child.kind() == "return_statement")
        }
        "if_statement" | "foreach_statement" => !has_assignment,
        "method_declaration" => {
            !has_assignment
                && parent
                    .child_by_field_name("returns")
                    .is_some_and(|returns| &source[returns.byte_range()] == "void")
                && parent
                    .child_by_field_name("parameters")
                    .is_some_and(|parameters| !contains_syntax(parameters, &["out"]))
                && !parent.named_children(&mut parent.walk()).any(|child| {
                    child.kind() == "modifier" && &source[child.byte_range()] == "async"
                })
        }
        _ => false,
    }
}

// Keep each constructor invocation intact. Switching just its argument can
// change interpolated-string handler binding or CallerArgumentExpression.
fn exception_creation(node: Node<'_>, source: &str) -> Option<Switch> {
    let argument = node.parent().filter(|n| n.kind() == "argument")?;
    let list = argument.parent().filter(|n| n.kind() == "argument_list")?;
    if first_syntax_child(list)? != argument {
        return None;
    }
    let creation = list
        .parent()
        .filter(|n| n.kind() == "object_creation_expression")?;
    let throw = creation
        .parent()
        .filter(|n| n.kind() == "throw_expression")?;
    let arrow = throw
        .parent()
        .filter(|n| n.kind() == "arrow_expression_clause")?;
    if arrow.parent()?.kind() != "method_declaration"
        || creation.child_by_field_name("initializer").is_some()
        || !is_single_line_expression(&source[creation.byte_range()])
        || contains_syntax(
            creation,
            &[
                "declaration_expression",
                "declaration_pattern",
                "lambda_expression",
                "anonymous_method_expression",
                "block",
                "comment",
            ],
        )
    {
        return None;
    }
    Some(Switch::ExceptionCreation(creation.byte_range()))
}

fn stryker_edits<'a>(node: Node<'_>, source: &'a str, edits: &mut Vec<Edit<'a>>) {
    let text = |node: Node<'_>| &source[node.byte_range()];
    let mut add = |range, replacement: Cow<'a, str>| {
        let switch = if node.kind() == "boolean_literal" && can_switch_boolean_return(node, source)
        {
            Some(Switch::Expression(node.byte_range()))
        } else if node.parent().is_some_and(|parent| {
            parent.kind() == "if_statement" && parent.child_by_field_name("condition") == Some(node)
        }) && (replacement.starts_with("!(")
            || (node.kind() == "prefix_unary_expression" && text(node).starts_with('!')))
        {
            if_condition_switch(node, source)
        } else if is_string(node) {
            exception_creation(node, source)
        } else if replacement.as_ref() == "{}" && can_skip_statement_block(node, source) {
            Some(Switch::SkipBlock)
        } else if replacement.as_ref() == ";" && can_skip_invocation(node) {
            Some(Switch::SkipStatement)
        } else if node.kind() == "is_pattern_expression"
            && node
                .child_by_field_name("pattern")
                .is_some_and(|pattern| can_switch_null_condition(node, pattern, source))
        {
            Some(Switch::Expression(node.byte_range()))
        } else {
            None
        };
        let block = node.kind() == "block";
        let epilogue = if block {
            block_epilogue(node, source)
        } else {
            String::new()
        };
        // A removed closure can change synthesized metadata in the reference assembly.
        let repair_may_change_reference = epilogue == " return default;"
            && (ancestors(node).any(|parent| parent.kind() == "local_function_statement")
                || contains_syntax(
                    node,
                    &[
                        "lambda_expression",
                        "anonymous_method_expression",
                        "local_function_statement",
                    ],
                ));
        edits.push(Edit {
            block,
            block_epilogue: epilogue,
            repair_may_change_reference,
            pattern_statement: pattern_statement(node),
            preserves_assignment_on_removal: node.kind() == "block"
                && node.parent().is_some_and(|parent| {
                    matches!(
                        parent.kind(),
                        "foreach_statement" | "for_statement" | "while_statement"
                    )
                })
                && !contains_syntax(
                    node,
                    &[
                        "return_statement",
                        "throw_statement",
                        "assignment_expression",
                        "out",
                        "goto_statement",
                        "break_statement",
                        "continue_statement",
                        "yield_statement",
                        "++",
                        "--",
                    ],
                ),
            terminal_throw: node.kind() == "throw_statement"
                && node.parent().is_some_and(|body| {
                    body.kind() == "block"
                        && node.next_named_sibling().is_none()
                        && block_epilogue(body, source) == " return default;"
                        && body
                            .parent()
                            .is_some_and(|owner| owner.kind() == "method_declaration")
                }),
            range,
            replacement,
            switch,
        })
    };
    if negatable_condition(node) {
        add(node.byte_range(), Cow::Owned(format!("!({})", text(node))));
    }

    let replacement = match node.kind() {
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
            if let Some((range, replacement)) = linq_edit(node, source) {
                add(range, Cow::Borrowed(replacement));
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
            add(node.byte_range(), Cow::Owned(replacement));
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

// Audit only. Keep spelling, placeholders, escapes, delimiters and lengths.
// A case-only literal change is a hypothesis, never authority to skip a build.
fn message_shape(source: &str, ranges: &[Range<usize>]) -> Option<String> {
    if ranges.is_empty() {
        return None;
    }
    let mut bytes = source.as_bytes().to_vec();
    for range in ranges {
        bytes[range.clone()].make_ascii_lowercase();
    }
    Some(format!("{:X}", Sha256::digest(bytes)))
}

#[test]
fn message_shape_preserves_interpolation_and_non_message_text() {
    let mut parser = Parser::new();
    parser
        .set_language(&tree_sitter_c_sharp::LANGUAGE.into())
        .unwrap();
    let mut shape = |source: &str| {
        discover(&mut parser, "A.cs", source, true)
            .unwrap()
            .message_shape
    };
    let original = r#"class A { void Fail(int n) => throw new Exception($"Bad {n}"); }"#;
    let key = shape(original);
    assert!(key.is_some());
    assert_eq!(key, shape(&original.replace("Bad", "bad")));
    for edited in [
        original.replace("{n}", "{N}"),
        original.replace("Bad", "Dad"),
        original.replace("Fail", "fail"),
        original.replace("Bad", "bad "),
    ] {
        assert_ne!(key, shape(&edited));
    }
    assert_eq!(None, shape(r#"class A { const string Key = "Bad"; }"#));
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn switch_exception_constructors_without_rebinding_arguments() {
        let source = r#"class C {
            void A(string p) => throw new E("bad", p);
            void B(int n) => throw new E($"bad {n}");
            void C1() => throw new E("a", "b");
            E D() => new E("plain");
            void F() => throw new E(Get("nested"));
            void G() => throw new E($"bad {Get(out var n)}");
        }"#;
        let mut parser = Parser::new();
        parser
            .set_language(&tree_sitter_c_sharp::LANGUAGE.into())
            .unwrap();
        let file = discover(&mut parser, "C.cs", source, true).unwrap();
        let edits = file
            .mutations
            .iter()
            .filter(|m| m.needs_isolated_compile())
            .collect::<Vec<_>>();
        assert_eq!(edits.len(), 3);
        let text = instrument(source, &file.mutations, "ACTIVE").unwrap();
        assert!(text.contains(r#"? (new E("", p)) : (new E("bad", p))"#));
        assert!(text.contains(r#"? (new E($"")) : (new E($"bad {n}"))"#));
        assert!(text.contains(r#"? (new E("", "b")) : (new E("a", "b"))"#));
    }

    #[test]
    fn block_switches_keep_unsafe_assignment_and_jump_paths_fresh() {
        let source = r#"
            class C
            {
                void Keep(int[] values)
                {
                    foreach (var value in values) Use(value);
                    foreach (var value in values) { Use(value); }
                }

                bool TryGet(bool flag, out int value)
                {
                    if (flag) { value = 1; return true; }
                    if (!flag) { value = 2; }
                    value = 0;
                    return false;
                }

                void Fill(out int value) { value = 3; }
                void Use(int value) {}
            }
        "#;
        let mut parser = Parser::new();
        parser
            .set_language(&tree_sitter_c_sharp::LANGUAGE.into())
            .unwrap();
        let edits = discover(&mut parser, "C.cs", source, true)
            .unwrap()
            .mutations;
        let switched: Vec<_> = edits
            .iter()
            .filter(|edit| matches!(edit.switch, Some(Switch::SkipBlock)))
            .collect();
        assert_eq!(switched.len(), 3);
        assert!(switched
            .iter()
            .any(|edit| edit.original == "{ Use(value); }"));
        assert!(switched
            .iter()
            .any(|edit| edit.original == "{ value = 1; return true; }"));
        assert!(switched.iter().any(|edit| edit.original.starts_with(
            "{
                    foreach"
        )));
        assert!(edits
            .iter()
            .any(|edit| edit.original == "{ value = 2; }" && !edit.can_switch()));
        assert!(edits
            .iter()
            .any(|edit| edit.original == "{ value = 3; }" && !edit.can_switch()));
        let instrumented = instrument(source, &edits, "MUTANT").unwrap();
        assert!(!parser
            .parse(&instrumented, None)
            .unwrap()
            .root_node()
            .has_error());
    }

    #[test]
    fn stryker_profile_discovers_broad_edits_outside_attributes_and_defaults() {
        let source = r#"
            [Example("😀")]
            class Sample
            {
                private const bool Constant = true;
                bool Check(string? input, bool enabled = true)
                {
                    if (input is null || enabled)
                        System.GC.KeepAlive("value");
                    return !enabled;
                }
            }
        "#;
        let mut parser = Parser::new();
        parser
            .set_language(&tree_sitter_c_sharp::LANGUAGE.into())
            .unwrap();

        let binary = discover(&mut parser, "Sample.cs", source, false).unwrap();
        assert_eq!(binary.mutations.len(), 1);
        assert_eq!(binary.mutations[0].original, "||");

        let expanded = discover(&mut parser, "Sample.cs", source, true).unwrap();
        let replacements: Vec<_> = expanded
            .mutations
            .iter()
            .map(|mutation| mutation.replacement.as_ref())
            .collect();
        assert_eq!(
            replacements,
            [
                "{}",
                "!(input is null || enabled)",
                "input is not null || enabled",
                "&&",
                ";",
                "\"\"",
                "enabled"
            ]
        );
        let condition = &expanded.mutations[1];
        let offset = source.find("input is null").unwrap();
        assert_eq!(condition.offset, source[..offset].encode_utf16().count());
        assert!(condition
            .apply(source)
            .contains("if (!(input is null || enabled))"));
        let removal = expanded
            .mutations
            .iter()
            .find(|edit| edit.replacement == ";")
            .unwrap();
        let instrumented = instrument(source, &expanded.mutations, "MUTANT").unwrap();
        assert!(instrumented.contains(&format!(
            "{{ if (global::System.Environment.GetEnvironmentVariable(\"MUTANT\") != \"{}\") System.GC.KeepAlive(\"value\"); }}",
            removal.id
        )));
        assert!(instrumented.contains("(input is null || enabled) ? true : false"));
        assert!(instrumented.contains("(input is null && enabled) ? true : false"));
    }
    #[test]
    fn switch_whole_if_negations_with_independent_compile_checks() {
        let source = r#"class C {
            void M(bool flag, int i) {
                if (flag) Call();
                if (!Check(i)) Call();
                if (flag && i > 0) Call();
                if (!Try(out var value)) Call();
                if (Check(() => flag)) Call();
                if (i /* preserve */ > 1) Call();
                while (flag) Call();
            }
        }"#;
        let mut parser = Parser::new();
        parser
            .set_language(&tree_sitter_c_sharp::LANGUAGE.into())
            .unwrap();
        let edits = discover(&mut parser, "C.cs", source, true)
            .unwrap()
            .mutations;
        let checked: Vec<_> = edits
            .iter()
            .filter(|edit| edit.needs_isolated_compile())
            .map(|edit| (edit.line, edit.replacement.as_ref()))
            .collect();
        assert_eq!(
            checked,
            [(3, "!(flag)"), (4, "Check(i)"), (5, "!(flag && i > 0)")]
        );
        let switched = instrument(source, &edits, "ACTIVE").unwrap();
        for edit in edits.iter().filter(|edit| edit.can_switch()) {
            assert_eq!(switched.matches(&edit.id).count(), 1);
        }
        let removal = edits
            .iter()
            .find(|edit| edit.line == 4 && edit.needs_isolated_compile())
            .unwrap();
        assert_eq!(removal.original, "!Check(i)");
        assert!(switched.contains(&format!(
            r#"== "{}") ? ((Check(i)) ? true : false) : ((!Check(i)) ? true : false)"#,
            removal.id
        )));
        assert!(switched.contains("((!(flag && i > 0)) ? true : false)"));
        assert!(switched.contains("((flag || i > 0) ? true : false)"));
        assert!(switched.contains("((flag && i >= 0) ? true : false)"));
        assert!(!parser
            .parse(&switched, None)
            .unwrap()
            .root_node()
            .has_error());
    }

    #[test]
    fn exception_argument_inside_condition_does_not_create_an_overlapping_switch() {
        let source = r#"class C {
            void M() { if (Check(new Exception("inner"))) Call(); }
            void Fail() => throw new Exception("outer");
        }"#;
        let mut parser = Parser::new();
        parser
            .set_language(&tree_sitter_c_sharp::LANGUAGE.into())
            .unwrap();
        let edits = discover(&mut parser, "C.cs", source, true)
            .unwrap()
            .mutations;
        let literal = |text| edits.iter().find(|edit| edit.original == text).unwrap();
        assert!(!literal(r#""inner""#).can_switch());
        assert!(literal(r#""outer""#).needs_isolated_compile());
        let condition = edits
            .iter()
            .find(|edit| edit.original == r#"Check(new Exception("inner"))"#)
            .unwrap();
        assert!(condition.needs_isolated_compile());
        let switched = instrument(source, &edits, "ACTIVE").unwrap();
        assert!(switched.contains(&format!(
            r#"== "{}") ? ((!(Check(new Exception("inner")))) ? true : false)"#,
            condition.id
        )));
        assert!(!parser
            .parse(&switched, None)
            .unwrap()
            .root_node()
            .has_error());
    }

    #[test]
    fn if_condition_switching_leaves_bindings_assignments_and_callbacks_fresh() {
        let source = r#"
            class C {
                void M(object value, int i, bool flag) {
                    if (i > 0) Call();
                    if (value is string text && text.Length > 0) Call();
                    if (Try(out var result) && result > 0) Call();
                    if ((i = 1) > 0) Call();
                    if (Test(() => { if (i > 1) Call(); return true; }) && flag) Call();
                    if (i /* keep this trivia */ > 0) Call();
                    if (i >
                        0) Call();
                    while (i > 0) Call();
                }
            }
        "#;
        let mut parser = Parser::new();
        parser
            .set_language(&tree_sitter_c_sharp::LANGUAGE.into())
            .unwrap();
        let edits = discover(&mut parser, "C.cs", source, true)
            .unwrap()
            .mutations;
        let relational = edits.iter().filter(|edit| edit.original == ">");
        let lines: Vec<_> = relational.clone().map(|edit| edit.line).collect();
        assert_eq!(lines, [4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 12, 12]);
        let switched: Vec<_> = relational
            .filter(|edit| edit.can_switch())
            .map(|edit| edit.line)
            .collect();
        assert_eq!(switched, [4, 4, 8, 8]);
        assert!(edits
            .iter()
            .filter(|edit| edit.original == "&&")
            .all(|edit| !edit.can_switch()));
        let instrumented = instrument(source, &edits, "SELECTOR").unwrap();
        assert!(!parser
            .parse(&instrumented, None)
            .unwrap()
            .root_node()
            .has_error());
    }

    #[test]
    fn replacements_preserve_adjacent_binary_and_unary_tokens() {
        let mut parser = Parser::new();
        parser
            .set_language(&tree_sitter_c_sharp::LANGUAGE.into())
            .unwrap();
        for (source, expected) in [
            ("class C { int M(int a, int b) => a+-b; }", "a+ +b"),
            ("class C { int M(int a, int b) => a-+b; }", "a- -b"),
        ] {
            let discovery = discover(&mut parser, "C.cs", source, true).unwrap();
            let edited: Vec<_> = discovery
                .mutations
                .iter()
                .map(|m| m.apply(source))
                .collect();
            assert_eq!(edited.len(), 2);
            assert!(edited[1].contains(expected));
            assert!(edited
                .iter()
                .all(|text| { !parser.parse(text, None).unwrap().root_node().has_error() }));
        }
    }
    #[test]
    fn profile_preserves_conditional_trivia_and_discovers_member_and_initializer_edits() {
        let source =
            "class C { object M(bool f, C values) => f ? new C { values }\n    : values.Any(); }";
        let mut parser = Parser::new();
        parser
            .set_language(&tree_sitter_c_sharp::LANGUAGE.into())
            .unwrap();
        let discovery = discover(&mut parser, "C.cs", source, true).unwrap();
        let edits: Vec<_> = discovery
            .mutations
            .iter()
            .map(|mutation| mutation.replacement.as_ref())
            .collect();
        assert_eq!(
            edits,
            [
                "(true?new C { values }\n:values.Any())",
                "(false?new C { values }\n:values.Any())",
                "{}",
                "All",
            ]
        );
    }
    #[test]
    fn block_probe_wraps_nested_blocks_without_replacing_their_contents() {
        let source = "class C { void Run(bool flag) { if (flag) { Work(); } } void Work() {} }";
        let mut parser = Parser::new();
        parser
            .set_language(&tree_sitter_c_sharp::LANGUAGE.into())
            .unwrap();
        let discovery = discover(&mut parser, "C.cs", source, true).unwrap();
        let blocks: Vec<_> = discovery
            .mutations
            .iter()
            .filter(|mutation| mutation.is_block())
            .collect();
        assert_eq!(blocks.len(), 2);
        let compiled = instrument_blocks(source, &blocks, "SELECTOR");
        assert_eq!(compiled.matches("GetEnvironmentVariable").count(), 2);
        assert!(compiled.contains("Work();"));
        assert!(!parser
            .parse(&compiled, None)
            .unwrap()
            .root_node()
            .has_error());
    }
    #[test]
    fn value_returning_method_block_probe_has_a_default_exit() {
        let source = "class C { object Value() { return new object(); } }";
        let mut parser = Parser::new();
        parser
            .set_language(&tree_sitter_c_sharp::LANGUAGE.into())
            .unwrap();
        let discovery = discover(&mut parser, "C.cs", source, true).unwrap();
        let blocks: Vec<_> = discovery
            .mutations
            .iter()
            .filter(|mutation| mutation.is_block())
            .collect();
        let compiled = instrument_blocks(source, &blocks, "SELECTOR");
        assert!(compiled.contains("return new object(); } return default; }"));
        assert!(!parser
            .parse(&compiled, None)
            .unwrap()
            .root_node()
            .has_error());
    }
    #[test]
    fn nested_pattern_probe_keeps_the_outer_and_inner_controls_separable() {
        let source = "class C { int Value(object value) { if (value is not string name) return 0; return name.Length; } }";
        let mut parser = Parser::new();
        parser
            .set_language(&tree_sitter_c_sharp::LANGUAGE.into())
            .unwrap();
        let discovery = discover(&mut parser, "C.cs", source, true).unwrap();
        let groups: Vec<_> =
            instrument_pattern_groups(source, &discovery.mutations, "SELECTOR").collect();
        assert_eq!(groups.len(), 1);
        let (block, pattern, combined, isolated) = &groups[0];
        assert!(combined.contains(block.as_str()) && combined.contains(pattern));
        assert!(isolated.contains(pattern) && !isolated.contains(block.as_str()));
        assert!(combined.contains("if (value is string name) return 0;"));
        assert_eq!(isolated.matches("return name.Length;").count(), 2);
        for variant in [combined, isolated] {
            assert!(!parser.parse(variant, None).unwrap().root_node().has_error());
        }
    }
    #[test]
    fn guarded_out_parameter_gets_assigned_on_the_empty_path() {
        let source = "class C { bool Try(out int result) { if (true) { result = 1; return true; } else { result = 0; return false; } } }";
        let mut parser = Parser::new();
        parser
            .set_language(&tree_sitter_c_sharp::LANGUAGE.into())
            .unwrap();
        let discovery = discover(&mut parser, "C.cs", source, true).unwrap();
        let block = discovery
            .mutations
            .iter()
            .find(|mutation| mutation.is_block())
            .unwrap();
        let compiled = instrument_blocks(source, &[block], "SELECTOR");
        assert!(compiled.contains("result = default; return default;"));
        assert!(!parser
            .parse(&compiled, None)
            .unwrap()
            .root_node()
            .has_error());
    }
    #[test]
    fn guarded_value_callables_restore_the_empty_path_exit() {
        let source = "class C { System.Func<int> F = () => { return 1; }; public static C operator +(C a, C b) { return a; } int M() { int Local() { return 1; } return Local(); } }";
        let mut parser = Parser::new();
        parser
            .set_language(&tree_sitter_c_sharp::LANGUAGE.into())
            .unwrap();
        let discovery = discover(&mut parser, "C.cs", source, true).unwrap();
        let blocks: Vec<_> = discovery
            .mutations
            .iter()
            .filter(|mutation| mutation.is_block())
            .collect();
        let compiled = instrument_blocks(source, &blocks, "SELECTOR");
        assert_eq!(compiled.matches("return default;").count(), 4);
        assert!(!parser
            .parse(&compiled, None)
            .unwrap()
            .root_node()
            .has_error());
    }

    #[test]
    fn block_repair_can_remove_synthesized_reference_metadata() {
        let source = "class C {
            int Simple() { return 1; }
            int WithLambda() { System.Func<int> f = () => 1; return f(); }
            int WithLocal(int x) { int Local() { return x; } return Local(); }
        }";
        let mut parser = Parser::new();
        parser
            .set_language(&tree_sitter_c_sharp::LANGUAGE.into())
            .unwrap();
        let discovery = discover(&mut parser, "C.cs", source, true).unwrap();
        let hinted: Vec<_> = discovery
            .mutations
            .iter()
            .filter(|mutation| mutation.repair_may_change_reference)
            .map(|mutation| mutation.original)
            .collect();
        assert_eq!(
            hinted,
            [
                "{ System.Func<int> f = () => 1; return f(); }",
                "{ int Local() { return x; } return Local(); }",
                "{ return x; }",
            ]
        );
    }

    #[test]
    fn missing_return_repair_is_limited_to_body_removal_and_terminal_throw() {
        let source = "class C { int Body() { return 1; } int Throw(bool flag) { if (flag) return 1; throw new System.Exception(); } void Void() { Call(); } }";
        let mut parser = Parser::new();
        parser
            .set_language(&tree_sitter_c_sharp::LANGUAGE.into())
            .unwrap();
        let edits = discover(&mut parser, "C.cs", source, true)
            .unwrap()
            .mutations;
        let repairs: Vec<_> = edits
            .iter()
            .filter_map(|edit| edit.repair_missing_return(source))
            .collect();
        assert_eq!(repairs.len(), 3);
        assert!(repairs
            .iter()
            .any(|text| text.contains("int Body() { return default; }")));
        assert!(repairs
            .iter()
            .any(|text| text.contains("if (flag) return 1; return default;")));
        assert!(!repairs
            .iter()
            .any(|text| text.contains("void Void() { return default; }")));
    }
    #[test]
    fn mixed_operator_uses_the_innermost_relational_alternative() {
        let source = "class C { bool M(C values) => values.Count > 1; }";
        let mut parser = Parser::new();
        parser
            .set_language(&tree_sitter_c_sharp::LANGUAGE.into())
            .unwrap();
        let edits = discover(&mut parser, "C.cs", source, true)
            .unwrap()
            .mutations;
        let groups = mixed_binary_probes(&mut parser, source, &edits, "SELECTOR");
        assert_eq!(groups.len(), 1);
        let (outer, child, text) = &groups[0];
        assert_eq!(edits[*outer].replacement, "<");
        assert_eq!(edits[*child].replacement, "Sum");
        assert!(text.contains("? values.Count < 1 :"));
        assert!(text.contains("? values.Sum : values.Count) > 1"));
        assert!(!parser.parse(text, None).unwrap().root_node().has_error());
    }

    #[test]
    fn loop_rollback_exemption_requires_no_control_flow_or_assignment() {
        let source = "class C { void M(int[] xs) { foreach (var x in xs) { Call(x!); } foreach (var x in xs) { xs[0] = x; } foreach (var x in xs) { xs[0]++; } } }";
        let mut parser = Parser::new();
        parser
            .set_language(&tree_sitter_c_sharp::LANGUAGE.into())
            .unwrap();
        let edits = discover(&mut parser, "C.cs", source, true)
            .unwrap()
            .mutations;
        let exempt: Vec<_> = edits
            .iter()
            .filter(|edit| edit.preserves_assignment_on_removal)
            .collect();
        assert_eq!(exempt.len(), 1);
        assert!(exempt[0].original.contains("Call(x!);"));
    }
}

use sha2::{Digest, Sha256};
use std::borrow::Cow;
use std::collections::BTreeMap;
use std::fmt::Write;
use std::io;
use std::ops::Range;
use std::rc::Rc;
use tree_sitter::{Node, Parser};

pub struct Mutation<'a> {
    pub id: String,
    pub line: usize,
    pub original: &'a str,
    pub replacement: Replacement<'a>,
    pub offset: usize,
    start: usize,
    end: usize,
    switch: Option<Rc<Switch>>,
}

/// What an edit puts in place of the original. Keep both block flags in the
/// block variant so they do not make every mutation larger.
pub enum Replacement<'a> {
    Text(Cow<'a, str>),
    Block {
        returns_default: bool,
        probably_ignored: bool,
    },
}

impl Replacement<'_> {
    /// The text that names the mutation. A removed block is `{}` in every report.
    pub fn text(&self) -> &str {
        match self {
            Self::Text(text) => text,
            Self::Block { .. } => "{}",
        }
    }
}

#[derive(serde::Serialize)]
pub struct SourceEdit {
    // Match .NET string indexing, including supplementary characters.
    offset: usize,
    length: usize,
    replacement: String,
}

impl Mutation<'_> {
    pub fn removes_block(&self) -> bool {
        !matches!(self.replacement, Replacement::Text(_))
    }

    pub fn probably_ignored(&self) -> bool {
        matches!(
            self.replacement,
            Replacement::Block {
                probably_ignored: true,
                ..
            }
        )
    }

    pub fn range(&self) -> Range<usize> {
        self.start..self.end
    }

    pub fn edit(&self, source: &str) -> SourceEdit {
        let left = &source[..self.start];
        let right = &source[self.end..];
        let replacement = match &self.replacement {
            Replacement::Block {
                returns_default: true,
                ..
            } => "{ return default; }",
            replacement => replacement.text(),
        };
        let before = separator(left, replacement);
        let after = separator(replacement, right);
        SourceEdit {
            offset: self.offset,
            length: self.original.encode_utf16().count(),
            replacement: format!("{before}{replacement}{after}"),
        }
    }

    #[cfg(test)]
    fn apply(&self, source: &str) -> String {
        let edit = self.edit(source);
        let mut units: Vec<_> = source.encode_utf16().collect();
        units.splice(
            edit.offset..edit.offset + edit.length,
            edit.replacement.encode_utf16(),
        );
        String::from_utf16(&units).unwrap()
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

/// An expression whose mutations share one build. Every operator inside `range`
/// belongs to it. Mutations share it, so that one with no switch stays small.
struct Switch {
    range: Range<usize>,
    form: Form,
}

/// How to choose between the alternatives without changing the type of the expression
/// or the conversion that C# applies to it.
#[derive(Clone, Copy)]
enum Form {
    Value,
    Condition,
    /// The offset of `=>` and the end of the property that it belongs to.
    Getter(usize, usize),
    /// A whole statement, so that a call sees the arguments that a fresh build would give it.
    Statement,
    /// Leave the block at whose start the empty range lies.
    Exit(&'static str),
}

fn switch_for(node: Node<'_>, source: &str) -> Option<Switch> {
    match node.kind() {
        "method_declaration" => switch_method(node, source),
        "property_declaration" => switch_getter(node, source),
        "if_statement" => {
            let condition = node.child_by_field_name("condition")?;
            (is_single_line(condition, source) && is_simple_condition(condition)).then(|| Switch {
                range: condition.byte_range(),
                form: Form::Condition,
            })
        }
        "expression_statement" => switch_statement(node, source),
        "return_statement" => switch_returned_literal(node, source),
        _ => None,
    }
}

/// The statement is copied for each alternative, so nothing in it may declare or assign a variable.
fn switch_statement(node: Node<'_>, source: &str) -> Option<Switch> {
    let is_call = first_syntax_child(node)?.kind() == "invocation_expression";
    (is_call
        && node.parent()?.kind() == "block"
        && is_single_line(node, source)
        && !contains_syntax(
            node,
            &[
                "lambda_expression",
                "anonymous_method_expression",
                "assignment_expression",
                "declaration_pattern",
                "declaration_expression",
                "var_pattern",
                "recursive_pattern",
                "list_pattern",
                "switch_expression",
                "out",
            ],
        ))
    .then(|| Switch {
        range: node.byte_range(),
        form: Form::Statement,
    })
}

/// In a `bool` method the literal needs no conversion, so any other `bool` can take its place.
fn switch_returned_literal(node: Node<'_>, source: &str) -> Option<Switch> {
    let literal = first_syntax_child(node).filter(|child| child.kind() == "boolean_literal")?;
    let function = ancestors(node).find(|parent| {
        matches!(
            parent.kind(),
            "method_declaration"
                | "local_function_statement"
                | "lambda_expression"
                | "anonymous_method_expression"
                | "accessor_declaration"
        )
    })?;
    (function.kind() == "method_declaration"
        && &source[function.child_by_field_name("returns")?.byte_range()] == "bool")
        .then(|| Switch {
            range: literal.byte_range(),
            form: Form::Value,
        })
}

/// Leaving a body at its start does the same as removing its statements.
fn switch_block(block: Node<'_>, source: &str, returns_default: bool) -> Option<Switch> {
    let owner = block.parent()?;
    let exit = match owner.kind() {
        "constructor_declaration" => "return;",
        "method_declaration" if returns_default => "return default;",
        _ => return None,
    };
    // Every `out` parameter needs a value before the method returns.
    let parameters = owner.child_by_field_name("parameters")?;
    let inside = block.start_byte() + 1;
    (!source[parameters.byte_range()]
        .split(|c: char| !c.is_alphanumeric())
        .any(|word| word == "out"))
    .then(|| Switch {
        range: inside..inside,
        form: Form::Exit(exit),
    })
}

/// Whether an empty body needs a `return` to compile, as Stryker.NET adds one there.
fn needs_default_return(block: Node<'_>, source: &str) -> bool {
    let Some(method) = block
        .parent()
        .filter(|parent| parent.kind() == "method_declaration")
    else {
        return false;
    };
    let Some(returns) = method.child_by_field_name("returns") else {
        return false;
    };
    returns.kind() != "ref_type"
        && &source[returns.byte_range()] != "void"
        && !method
            .named_children(&mut method.walk())
            .any(|child| child.kind() == "modifier" && &source[child.byte_range()] == "async")
        && block
            .named_children(&mut block.walk())
            .filter(|child| !child.is_extra())
            .last()
            .is_some_and(|last| {
                last.kind() == "return_statement" && first_syntax_child(last).is_some()
            })
}

fn is_single_line(node: Node<'_>, source: &str) -> bool {
    let text = &source[node.byte_range()];
    !(text.contains(['\r', '\n', '\u{85}', '\u{2028}', '\u{2029}'])
        || text.contains("//")
        || text.contains("/*"))
}

fn switch_getter(property: Node<'_>, source: &str) -> Option<Switch> {
    let returns = property.child_by_field_name("type")?;
    let mut cursor = property.walk();
    let arrow = property
        .children(&mut cursor)
        .find(|child| child.kind() == "arrow_expression_clause")?;
    let node = first_syntax_child(arrow)?;
    let fits = match (&source[returns.byte_range()], node.kind()) {
        ("bool", "binary_expression") => {
            !matches!(node.child_by_field_name("operator")?.kind(), "&&" | "||")
                && is_simple_condition(node)
        }
        ("string", "string_literal") => true,
        _ => false,
    };
    (fits && is_single_line(node, source)).then(|| Switch {
        range: node.byte_range(),
        form: Form::Getter(arrow.start_byte(), property.end_byte()),
    })
}

/// Accept only names, literals and calls. An assignment, a pattern or an `out` argument
/// could give a variable its value, and the statements after the condition may need it.
fn is_simple_condition(node: Node<'_>) -> bool {
    fn is_atom(node: Node<'_>) -> bool {
        match node.kind() {
            "identifier" | "string_literal" | "character_literal" | "integer_literal"
            | "null_literal" => true,
            "member_access_expression" => {
                node.child_by_field_name("expression")
                    .is_some_and(|receiver| {
                        receiver.kind() == "predefined_type" || is_atom(receiver)
                    })
                    && node
                        .child_by_field_name("name")
                        .is_some_and(|name| name.kind() == "identifier")
            }
            _ => false,
        }
    }

    fn is_operand(node: Node<'_>) -> bool {
        match node.kind() {
            "prefix_unary_expression" => {
                node.child(0).is_some_and(|token| token.kind() == "!")
                    && node.named_child(0).is_some_and(is_operand)
            }
            "invocation_expression" => {
                node.child_by_field_name("function").is_some_and(is_atom)
                    && node.child_by_field_name("arguments").is_some_and(|list| {
                        let mut cursor = list.walk();
                        let simple = list.named_children(&mut cursor).all(|argument| {
                            argument.kind() == "argument"
                                && argument.child_count() == 1
                                && argument.named_child(0).is_some_and(is_atom)
                        });
                        simple
                    })
            }
            "binary_expression" => is_simple_condition(node),
            _ => is_atom(node),
        }
    }

    let accepts = match node.child_by_field_name("operator").map(|op| op.kind()) {
        Some("==" | "!=" | "<" | "<=" | ">" | ">=") => is_atom,
        Some("&&" | "||") => is_operand,
        _ => return false,
    };
    node.kind() == "binary_expression"
        && ["left", "right"]
            .into_iter()
            .all(|side| node.child_by_field_name(side).is_some_and(accepts))
}

// Switch only complete return expressions with known primitive operands.
fn switch_method(method: Node<'_>, source: &str) -> Option<Switch> {
    let text = |node: Node<'_>| &source[node.byte_range()];
    let returns = text(method.child_by_field_name("returns")?);
    if !matches!(returns, "int" | "bool") {
        return None;
    }
    fn only_child(node: Node<'_>) -> Option<Node<'_>> {
        let mut cursor = node.walk();
        let mut children = node
            .named_children(&mut cursor)
            .filter(|child| child.kind() != "comment");
        let child = children.next()?;
        children.next().is_none().then_some(child)
    }

    let body = method.child_by_field_name("body")?;
    let node = match body.kind() {
        "arrow_expression_clause" => body
            .named_children(&mut body.walk())
            .find(|child| child.kind() == "binary_expression")?,
        "block" => {
            let statement = only_child(body).filter(|child| child.kind() == "return_statement")?;
            only_child(statement).filter(|child| child.kind() == "binary_expression")?
        }
        _ => return None,
    };
    if !is_single_line(node, source) {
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
    let eligible = match (returns, operator) {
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
    eligible.then(|| Switch {
        range: node.byte_range(),
        form: Form::Value,
    })
}

pub fn instrument(
    source: &str,
    mutations: &[Mutation<'_>],
    selector: &str,
    cache_index: Option<usize>,
) -> Option<String> {
    let mut expressions = BTreeMap::<_, (_, Vec<_>)>::new();
    for mutant in mutations {
        if let Some(switch) = &mutant.switch {
            let Switch { range, form } = switch.as_ref();
            expressions
                .entry((range.start, range.end))
                .or_insert((*form, Vec::new()))
                .1
                .push(mutant);
        }
    }
    if expressions.is_empty() {
        return None;
    }

    // The host supplies a GUID-based identifier and a fresh process or load
    // context per selection. Keep the cached value in the instrumented assembly.
    let helper = cache_index.map(|index| {
        let mut name = format!("RmutSwitch_{selector}_{index}");
        while source.contains(&name) {
            name.push('_');
        }
        name
    });
    let read = format!(r#"global::System.Environment.GetEnvironmentVariable("{selector}")"#);
    let selection = match &helper {
        Some(name) => format!("{name}.Value"),
        None => read.clone(),
    };

    let mut result = String::new();
    let mut cursor = 0;
    for ((start, end), (form, mutants)) in expressions {
        let original = &source[start..end];
        let select = |mutant: &Mutation<'_>| format!("{selection} == \"{}\"", mutant.id);
        if let Form::Exit(exit) = form {
            result.push_str(&source[cursor..start]);
            for mutant in mutants {
                write!(result, " if ({}) {{ {exit} }}", select(mutant))
                    .expect("writing to String cannot fail");
            }
            cursor = end;
            continue;
        }
        let alternatives = mutants.iter().map(|mutant| {
            let left = &source[start..mutant.start];
            let right = &source[mutant.end..end];
            let replacement = mutant.replacement.text();
            (select(mutant), format!("{left} {replacement} {right}"))
        });
        if let Form::Statement = form {
            result.push_str(&source[cursor..start]);
            result.push_str("{ ");
            for (selected, alternative) in alternatives {
                write!(result, "if ({selected}) {{ {alternative} }} else ")
                    .expect("writing to String cannot fail");
            }
            write!(result, "{{ {original} }} }}").expect("writing to String cannot fail");
            cursor = end;
            continue;
        }
        if let Form::Getter(arrow, property_end) = form {
            // Each `return` converts its own alternative to the type of the property.
            result.push_str(&source[cursor..arrow]);
            result.push_str("{ get { ");
            for (selected, alternative) in alternatives {
                write!(result, "if ({selected}) return {alternative}; ")
                    .expect("writing to String cannot fail");
            }
            result.push_str("return");
            result.push_str(&source[arrow + "=>".len()..property_end]);
            result.push_str(" } }");
            cursor = property_end;
            continue;
        }
        // A condition can have any type with a truth operator, so test each alternative by itself.
        let test = match form {
            Form::Condition => " ? true : false",
            _ => "",
        };
        result.push_str(&source[cursor..start]);
        result.push('(');
        for (selected, alternative) in alternatives {
            write!(result, "{selected} ? (({alternative}){test}) : ")
                .expect("writing to String cannot fail");
        }
        write!(result, "(({original}){test}))").expect("writing to String cannot fail");
        cursor = end;
    }
    result.push_str(&source[cursor..]);
    let Some(helper) = helper else {
        return Some(result);
    };
    // Appending leaves directives and usings in place. Unqualified lookup
    // reaches this type in either the global or a file-scoped namespace.
    writeln!(
        result,
        r#"
internal static class {helper}
{{
    internal static readonly string Value =
        {read} ?? "";
}}"#
    )
    .expect("writing to String cannot fail");
    Some(result)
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
    active_source: &str,
    stryker: bool,
    switched: bool,
) -> io::Result<Discovery<'a>> {
    let tree = parser
        .parse(active_source, None)
        .ok_or_else(|| io::Error::other("C# parsing failed"))?;
    if tree.root_node().has_error() {
        return Err(io::Error::other(
            "C# syntax is unsupported by the Rust parser",
        ));
    }
    let mut cursor = tree.walk();
    let mut edits = Vec::new();
    let mut can_instrument = switched;
    let mut excluded_end = 0;
    let mut misread = None;
    // The walk reaches a member or a statement before the expressions inside it.
    let mut switchable = None;
    'walk: loop {
        let node = cursor.node();
        if node.kind() == "preproc_if" || node.kind() == "#if" {
            return Err(io::Error::other("unresolved conditional compilation"));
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
        if stryker && node.start_byte() >= excluded_end && skip_stryker_subtree(node, source) {
            excluded_end = node.end_byte();
        }
        let included = node.start_byte() >= excluded_end;
        if switched
            && matches!(
                node.kind(),
                "method_declaration" | "property_declaration" | "if_statement"
            )
            || switched
                && stryker
                && matches!(node.kind(), "expression_statement" | "return_statement")
        {
            switchable = switch_for(node, source).map(Rc::new);
        }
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
                        "^" => &["=="][..],
                        "<<" => &[">>", ">>>"][..],
                        ">>" => &["<<", ">>>"][..],
                        ">>>" => &["<<", ">>"][..],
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
                    let operator = operator.byte_range();
                    let switch = switchable.clone().filter(|switch: &Rc<Switch>| {
                        switch.range.contains(&operator.start)
                            && !matches!(switch.form, Form::Statement)
                    });
                    for &replacement in alternatives {
                        edits.push(Edit {
                            range: operator.clone(),
                            replacement: Replacement::Text(Cow::Borrowed(replacement)),
                            switch: switch.clone(),
                        });
                    }
                }
            }
        }
        if included && node.kind() == "cast_expression" {
            if let Some(operator) = operator_read_as_cast(node, source) {
                misread = Some(operator.start);
                let concatenates = stryker
                    && &source[operator.clone()] == "+"
                    && node
                        .child_by_field_name("value")
                        .and_then(first_syntax_child)
                        .is_some_and(is_string);
                if !concatenates {
                    for &replacement in replacements(&source[operator.clone()]) {
                        edits.push(Edit {
                            range: operator.clone(),
                            replacement: Replacement::Text(Cow::Borrowed(replacement)),
                            switch: None,
                        });
                    }
                }
            }
        }
        // The unary operator inside a misread cast is the binary one added above.
        if stryker && included && misread != Some(node.start_byte()) {
            stryker_edits(node, source, switched, switchable.as_ref(), &mut edits);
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
                let identity = format!("{offset}:{original}:{}:{path}", replacement.text());
                Mutation {
                    id: format!("{:X}", Sha256::digest(identity.as_bytes())),
                    line,
                    original,
                    replacement,
                    offset,
                    start: range.start,
                    end: range.end,
                    switch,
                }
            },
        )
        .collect();
    Ok(Discovery {
        mutations,
        can_instrument,
    })
}

struct Edit<'a> {
    range: Range<usize>,
    replacement: Replacement<'a>,
    switch: Option<Rc<Switch>>,
}

fn skip_stryker_subtree(node: Node<'_>, source: &str) -> bool {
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

fn string_member<'a>(node: Node<'_>, source: &'a str) -> Option<&'a str> {
    let receiver = node.child_by_field_name("expression")?;
    if receiver.kind() != "predefined_type" || &source[receiver.byte_range()] != "string" {
        return None;
    }
    let name = node.child_by_field_name("name")?;
    Some(source[name.byte_range()].trim_start_matches('@'))
}

fn stryker_edits<'a>(
    node: Node<'_>,
    source: &'a str,
    switched: bool,
    switchable: Option<&Rc<Switch>>,
    edits: &mut Vec<Edit<'a>>,
) {
    let text = |node: Node<'_>| &source[node.byte_range()];
    if node.kind() == "block" && removable_block(node, source) {
        let returns_default = needs_default_return(node, source);
        edits.push(Edit {
            range: node.byte_range(),
            replacement: Replacement::Block {
                returns_default,
                probably_ignored: false,
            },
            switch: switched
                .then(|| switch_block(node, source, returns_default).map(Rc::new))
                .flatten(),
        });
        return;
    }
    // These edits compile wherever the original does. One edit that does not would cost
    // the whole shared build.
    let keeps_type = match node.kind() {
        // `~(a ^ b)` needs integers, and the right side of `??` can have another type.
        "binary_expression" => !node
            .child_by_field_name("operator")
            .is_some_and(|op| matches!(op.kind(), "^" | "??")),
        "boolean_literal" | "string_literal" | "expression_statement" => true,
        "prefix_unary_expression" => text(node).starts_with('!'),
        _ => false,
    };
    let mut add = |range: Range<usize>, replacement| {
        let switch = switchable.filter(|switch| {
            keeps_type && switch.range.start <= range.start && range.end <= switch.range.end
        });
        edits.push(Edit {
            range,
            replacement: Replacement::Text(replacement),
            switch: switch.cloned(),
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

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn expanded_discovery_covers_assignments_shifts_patterns_and_array_initializers() {
        let source = r#"
          [assembly: Example("unchanged", true)]
          class C {
            void F(string s, int n, int? k, object x) {
              n += 1;
              n /= 2;
              k ??= 3;
              n |= 4;
              s += "text";
              int shifted = n >> 1;
              int xor = n ^ 1;
              if (x is C) {}
              bool typed = x is C;
              bool matched = x is { Length: > 0 };
              int[] array = new int[] { 1 };
            }
          }
        "#;
        let mut parser = Parser::new();
        parser
            .set_language(&tree_sitter_c_sharp::LANGUAGE.into())
            .unwrap();
        let discovery = discover(&mut parser, "C.cs", source, source, true, false).unwrap();
        let edits: Vec<_> = discovery
            .mutations
            .iter()
            .map(|mutant| (mutant.original, mutant.replacement.text()))
            .collect();
        for edit in [
            ("+=", "-="),
            ("/=", "*="),
            ("??=", "="),
            ("|=", "&="),
            ("|=", "^="),
            (">>", "<<"),
            (">>", ">>>"),
            ("^", "=="),
            ("n ^ 1", "~(n ^ 1)"),
            ("x is C", "!(x is C)"),
            (">", "<"),
            (">", ">="),
            ("{ 1 }", "{}"),
        ] {
            assert!(edits.contains(&edit), "missing {edit:?}: {edits:?}");
        }
        assert_eq!(edits.iter().filter(|(old, _)| *old == "+=").count(), 1);
        assert_eq!(edits.iter().filter(|(old, _)| *old == "x is C").count(), 1);
        assert!(!edits
            .iter()
            .any(|(old, _)| *old == "true" || old.contains("unchanged")));
    }

    #[test]
    fn expanded_discovery_mutates_coalescing_and_keyword_string_empty() {
        let source = r#"
            class C {
                string F(string? value) => value ?? string.Empty;
                string G(string? value) => value ?? throw new Exception();
                int[] H(int[]? value) => value ?? [];
                string I() => String.Empty;
            }
        "#;
        let mut parser = Parser::new();
        parser
            .set_language(&tree_sitter_c_sharp::LANGUAGE.into())
            .unwrap();
        let discovery = discover(&mut parser, "C.cs", source, source, true, false).unwrap();
        let edits: Vec<_> = discovery
            .mutations
            .iter()
            .map(|mutant| (mutant.original, mutant.replacement.text()))
            .collect();
        assert_eq!(
            edits,
            [
                ("value ?? string.Empty", "string.Empty"),
                ("string.Empty", "\"Stryker was here!\""),
                ("value ?? []", "[]"),
                ("value ?? []", "value"),
            ]
        );
        assert!(discover(&mut parser, "C.cs", source, source, false, false)
            .unwrap()
            .mutations
            .is_empty());
    }

    #[test]
    fn expanded_discovery_mutates_predefined_string_checks() {
        let source = r#"class C {
            bool F(string s) => string.IsNullOrEmpty(value: s);
            bool G(string s) => string.IsNullOrWhiteSpace(s);
            bool H(string s) => String.IsNullOrEmpty(s);
        }"#;
        let mut parser = Parser::new();
        parser
            .set_language(&tree_sitter_c_sharp::LANGUAGE.into())
            .unwrap();
        let discovery = discover(&mut parser, "C.cs", source, source, true, false).unwrap();
        let edits: Vec<_> = discovery
            .mutations
            .iter()
            .map(|mutant| (mutant.original, mutant.replacement.text()))
            .collect();
        assert_eq!(
            edits,
            [
                ("string.IsNullOrEmpty(value: s)", "(s!=null)"),
                ("string.IsNullOrEmpty(value: s)", "(s!=\"\")"),
                ("string.IsNullOrWhiteSpace(s)", "(s!=null)"),
                ("string.IsNullOrWhiteSpace(s)", "(s!=\"\")"),
                ("string.IsNullOrWhiteSpace(s)", "(s.Trim()!=\"\")"),
            ]
        );
    }

    #[test]
    fn only_a_bare_return_can_be_removed_as_a_statement() {
        let source = "class C { C F() { return /* trivia */ this; } void G() { return; } }";
        let mut parser = Parser::new();
        parser
            .set_language(&tree_sitter_c_sharp::LANGUAGE.into())
            .unwrap();
        let discovery = discover(&mut parser, "C.cs", source, source, true, false).unwrap();
        assert_eq!(
            discovery
                .mutations
                .iter()
                .filter(|mutant| mutant.replacement.text() == ";")
                .map(|mutant| mutant.original)
                .collect::<Vec<_>>(),
            ["return;"]
        );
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

        let binary = discover(&mut parser, "Sample.cs", source, source, false, false).unwrap();
        assert_eq!(binary.mutations.len(), 1);
        assert_eq!(binary.mutations[0].original, "||");

        let expanded = discover(&mut parser, "Sample.cs", source, source, true, false).unwrap();
        let replacements: Vec<_> = expanded
            .mutations
            .iter()
            .map(|mutation| mutation.replacement.text())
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
        assert!(instrument(source, &expanded.mutations, "MUTANT", Some(0)).is_none());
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
            let discovery = discover(&mut parser, "C.cs", source, source, true, false).unwrap();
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
        let discovery = discover(&mut parser, "C.cs", source, source, true, false).unwrap();
        let edits: Vec<_> = discovery
            .mutations
            .iter()
            .map(|mutation| mutation.replacement.text())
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

    fn edits(expression: &str, stryker: bool) -> Vec<String> {
        let source = format!("class C {{ object M() => {expression}; }}");
        let mut parser = Parser::new();
        parser
            .set_language(&tree_sitter_c_sharp::LANGUAGE.into())
            .unwrap();
        let mutations = discover(&mut parser, "C.cs", &source, &source, stryker, false)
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
            assert_eq!(edits(expression, false), expected, "{expression}");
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
            assert!(edits(expression, false).is_empty(), "{expression}");
        }
    }

    #[test]
    fn stryker_profile_edits_a_recovered_operator_once() {
        for (expression, expected) in [
            ("(a) - b", vec!["(a) + b"]),
            ("(a) - -b", vec!["(a) + -b", "(a) - +b"]),
            ("(a) + \"x\"", vec!["(a) + \"\""]),
            ("(int)-b", vec!["(int)+b"]),
        ] {
            assert_eq!(edits(expression, true), expected, "{expression}");
        }
    }

    #[test]
    fn switches_only_whole_expressions_that_keep_their_meaning() {
        for (member, expected) in [
            ("int M(int a, int b) => a + b * 2;", vec!["a + b * 2"; 2]),
            ("int M(int a) => /* note */ a + 1;", vec!["a + 1"]),
            ("bool M(int a, int b) => a < b;", vec!["a < b"; 2]),
            ("bool M(bool a, bool b) => a && b;", vec!["a && b"]),
            ("bool M(int a, int b) => a + 1 < b;", vec![""; 3]),
            ("int M(int a, long b) => a + b;", vec![""]),
            ("long M(int a, int b) => a + b;", vec![""]),
            ("int M(int a, int b) => (a + b);", vec![""]),
            ("int M(int a, int b) { return a + b; }", vec!["a + b"]),
            ("bool M(int a) { return a > 0; }", vec!["a > 0"; 2]),
            ("bool M(bool a, bool b) { return a && b; }", vec!["a && b"]),
            ("int M(int a) { return a + 2 * a; }", vec!["a + 2 * a"; 2]),
            ("int M(int a) { return F(a + 1); }", vec![""]),
            (
                "int M(int a) { // note\n return a + 1; /* end */ }",
                vec!["a + 1"],
            ),
            (
                "int M(int a) { return /* value */ a + 1 /* end */; }",
                vec!["a + 1"],
            ),
            ("int M(int a) { return a /* inside */ + 1; }", vec![""]),
            ("int M(int a) { /* note */ N(); return a + 1; }", vec![""]),
            ("int M(int a) { N(); return a + 1; }", vec![""]),
            ("int M(int a) { return a + \n1; }", vec![""]),
            ("int M(long a) { return a + 1; }", vec![""]),
            ("int P => 1 + 2;", vec![""]),
            // A property after a switched method must not inherit its range.
            ("int M(int a) => a + 1; int P => 1 + 2;", vec!["a + 1", ""]),
            ("bool P => i < w.Count;", vec!["i < w.Count"; 2]),
            ("bool P => a && b;", vec![""]),
            ("object P => a == b;", vec![""]),
            ("void M() { if (t == \"\") N(); }", vec!["t == \"\""]),
            ("void M() { if (s == null) N(); }", vec!["s == null"]),
            ("void M() { if (a < b && c) N(); }", vec!["a < b && c"; 3]),
            (
                "void M() { if (char.IsControl(c) && !q) N(); }",
                vec!["char.IsControl(c) && !q"],
            ),
            // These conditions give a variable its value.
            ("void M() { if (T(out x) && b) N(); }", vec![""]),
            ("void M() { if (T(out var x) && b) N(); }", vec![""]),
            ("void M() { if (o is int x && b) N(); }", vec![""]),
            ("void M() { if ((x = y) == z) N(); }", vec![""]),
            ("void M() { if (a // note\n && b) N(); }", vec![""]),
            ("void M() { if (b) N(a == c); }", vec![""]),
            ("void M() { while (a < b) N(); }", vec![""; 2]),
            // The condition of the inner statement ends the outer one.
            (
                "void M() { if (a < b) { if (N(a + b)) N(); } else if (c == d) N(); }",
                vec!["a < b", "a < b", "", "c == d"],
            ),
        ] {
            let source = format!("class C {{ {member} }}");
            let mut parser = Parser::new();
            parser
                .set_language(&tree_sitter_c_sharp::LANGUAGE.into())
                .unwrap();
            let mutations = discover(&mut parser, "C.cs", &source, &source, false, true)
                .unwrap()
                .mutations;
            let switched: Vec<_> = mutations
                .iter()
                .map(|mutation| {
                    mutation
                        .switch
                        .clone()
                        .map_or("", |switch| &source[switch.range.clone()])
                })
                .collect();
            assert_eq!(switched, expected, "{member}");
        }
    }

    #[test]
    fn caches_selection_once_per_file_and_avoids_shadowing() {
        let mut parser = Parser::new();
        parser
            .set_language(&tree_sitter_c_sharp::LANGUAGE.into())
            .unwrap();
        for source in [
            "#define FLAG\nnamespace A.B; class C { int M(int RmutSwitch_S_0) => RmutSwitch_S_0 * 3 + 2; } // end",
            "namespace A { class RmutSwitch_S_0 {} class C { int M(int x) => x * 3 + 2; } }",
        ] {
            let found = discover(&mut parser, "C.cs", source, source, false, true).unwrap();
            let inline = instrument(source, &found.mutations, "S", None).unwrap();
            assert_eq!(inline.matches("GetEnvironmentVariable(\"S\")").count(), 2);
            assert!(!inline.contains("internal static class"));
            for (index, helper) in [(0, "RmutSwitch_S_0_"), (1, "RmutSwitch_S_1")] {
                let switched = instrument(source, &found.mutations, "S", Some(index)).unwrap();
                assert_eq!(switched.matches("GetEnvironmentVariable(\"S\")").count(), 1);
                assert!(switched.contains(&format!("\ninternal static class {helper}\n")));
                assert!(switched.contains("static readonly string Value"));
                assert_eq!(switched.matches(&format!("{helper}.Value == ")).count(), 2);
                assert!(!parser.parse(&switched, None).unwrap().root_node().has_error(), "{switched}");
            }
        }
    }

    fn simplified_switches(source: &str, mutations: &[Mutation<'_>]) -> String {
        let mut switched = instrument(source, mutations, "S", Some(0)).unwrap();
        switched.truncate(
            switched
                .find("\ninternal static class RmutSwitch_S_0")
                .unwrap(),
        );
        for (index, mutation) in mutations.iter().enumerate() {
            switched = switched.replace(
                &format!("RmutSwitch_S_0.Value == \"{}\"", mutation.id),
                &format!("s{index}"),
            );
        }
        switched
    }

    #[test]
    fn keeps_the_conversions_of_getters_and_conditions() {
        let source = "class C {\n    bool P => // note\n        i < n;\n    void M() { if (a && !b) N(); }\n}\n";
        let mut parser = Parser::new();
        parser
            .set_language(&tree_sitter_c_sharp::LANGUAGE.into())
            .unwrap();
        let found = discover(&mut parser, "C.cs", source, source, false, true).unwrap();
        let switched = simplified_switches(source, &found.mutations);
        assert_eq!(
            switched,
            "class C {\n    bool P { get { if (s0) return i  >  n; if (s1) return i  <=  n; return // note\n        i < n; } }\n    void M() { if ((s2 ? ((a  ||  !b) ? true : false) : ((a && !b) ? true : false))) N(); }\n}\n"
        );
    }

    /// Every Stryker edit of the members, after `+` when it shares a build and `-` when it does not.
    fn forms(members: &str) -> Vec<String> {
        let source = format!("class C {{ {members} }}");
        let mut parser = Parser::new();
        parser
            .set_language(&tree_sitter_c_sharp::LANGUAGE.into())
            .unwrap();
        let found = discover(&mut parser, "C.cs", &source, &source, true, true).unwrap();
        if let Some(switched) = instrument(&source, &found.mutations, "S", Some(0)) {
            let tree = parser.parse(&switched, None).unwrap();
            assert!(!tree.root_node().has_error(), "{switched}");
        }
        found
            .mutations
            .iter()
            .map(|mutation| {
                let sign = if mutation.can_switch() { '+' } else { '-' };
                let edited = mutation.apply(&source);
                format!("{sign}{}", &edited["class C { ".len()..edited.len() - 2])
            })
            .collect()
    }

    #[test]
    fn switches_statements_literals_and_removed_bodies() {
        for (members, expected) in [
            ("C(int a) { x = a; }", vec!["+C(int a) {}"]),
            ("T M() { return x; }", vec!["+T M() { return default; }"]),
            (
                "T M(out int a) { return N(out a); }",
                vec!["-T M(out int a) { return default; }"],
            ),
            ("void M() { x = 1; }", vec!["-void M() {}"]),
            (
                "async Task<T> M() { return x; }",
                vec!["-async Task<T> M() {}"],
            ),
            ("string P => \"p\";", vec!["+string P => \"\";"]),
            ("object P => \"p\";", vec!["-object P => \"\";"]),
            (
                "bool M() { return true; }",
                vec![
                    "+bool M() { return default; }",
                    "+bool M() { return false; }",
                ],
            ),
            (
                "object M() { return true; }",
                vec![
                    "+object M() { return default; }",
                    "-object M() { return false; }",
                ],
            ),
            (
                "void M() { N(\"a\", b); }",
                vec![
                    "-void M() {}",
                    "+void M() { ; }",
                    "+void M() { N(\"\", b); }",
                ],
            ),
            // A copy of these statements would declare a variable twice or move the lambda.
            (
                "void M() { N(o is int i); }",
                vec![
                    "-void M() {}",
                    "-void M() { ; }",
                    "-void M() { N(o is not int i); }",
                ],
            ),
            (
                "void M() { N(o is { } i); }",
                vec![
                    "-void M() {}",
                    "-void M() { ; }",
                    "-void M() { N(o is not { } i); }",
                ],
            ),
            (
                "void M() { N(a ^ b); }",
                vec![
                    "-void M() {}",
                    "+void M() { ; }",
                    "-void M() { N(~(a ^ b)); }",
                    "-void M() { N(a == b); }",
                ],
            ),
            (
                "void M() { N(() => \"a\"); }",
                vec![
                    "-void M() {}",
                    "-void M() { ; }",
                    "-void M() { N(() => \"\"); }",
                ],
            ),
            (
                "void M() { if (a != null && !a.B(c)) x = 1; }",
                vec![
                    "-void M() {}",
                    "+void M() { if (!(a != null && !a.B(c))) x = 1; }",
                    "+void M() { if (a == null && !a.B(c)) x = 1; }",
                    "+void M() { if (a != null || !a.B(c)) x = 1; }",
                    "+void M() { if (a != null && a.B(c)) x = 1; }",
                ],
            ),
        ] {
            assert_eq!(forms(members), expected, "{members}");
        }
    }

    #[test]
    fn writes_statements_and_removed_bodies_into_one_source() {
        let source = "class C {\n    C(int a)\n    {\n        x = a;\n    }\n    T M() { N(\"b\"); return x; }\n}\n";
        let mut parser = Parser::new();
        parser
            .set_language(&tree_sitter_c_sharp::LANGUAGE.into())
            .unwrap();
        let found = discover(&mut parser, "C.cs", source, source, true, true).unwrap();
        let switched = simplified_switches(source, &found.mutations);
        assert_eq!(
            switched,
            "class C {\n    C(int a)\n    { if (s0) { return; }\n        x = a;\n    }\n    T M() { if (s1) { return default; } { if (s2) {  ;  } else if (s3) { N( \"\" ); } else { N(\"b\"); } } return x; }\n}\n"
        );
    }
}

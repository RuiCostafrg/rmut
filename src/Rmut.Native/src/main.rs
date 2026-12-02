mod discovery;

use std::collections::HashSet;

use serde::{de::DeserializeOwned, Deserialize, Serialize};
use std::io::{self, BufRead, BufReader, Write};
use tree_sitter::Parser;

#[derive(Clone, Copy, Debug, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
enum Outcome {
    Passed,
    TestFailed,
    Killed,
    Survived,
    BuildFailed,
    TimedOut,
    RunnerError,
    Ignored,
    HostCrashed,
}

#[derive(Deserialize, Serialize)]
struct RunResult {
    outcome: Outcome,
    details: Option<String>,
}

#[derive(Deserialize)]
struct Source {
    path: String,
    content: String,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Sources {
    result: RunResult,
    paths: Vec<Source>,
    selector: Option<String>,
    #[serde(default)]
    stryker_discovery: bool,
    block_probe_selector: Option<String>,
    #[serde(default)]
    ignore_blocks: bool,
    #[serde(default)]
    stryker_compatibility: bool,
}

#[derive(Serialize)]
struct MutantResult {
    id: String,
    path: String,
    line: usize,
    original: String,
    replacement: String,
    offset: usize,
    #[serde(rename = "rawOutcome", skip_serializing_if = "Option::is_none")]
    raw_outcome: Option<Outcome>,
    #[serde(rename = "rawDetails", skip_serializing_if = "Option::is_none")]
    raw_details: Option<String>,
    #[serde(flatten)]
    result: RunResult,
}

#[derive(Serialize)]
struct Report {
    baseline: RunResult,
    mutants: Vec<MutantResult>,
    #[serde(skip_serializing_if = "Option::is_none")]
    error: Option<RunResult>,
}

#[derive(Serialize)]
#[serde(
    tag = "command",
    rename_all = "camelCase",
    rename_all_fields = "camelCase"
)]
enum Request<'a> {
    Baseline,
    Sources,
    Prepare {
        files: Vec<InstrumentedSource>,
    },
    EvaluateSwitched {
        id: String,
    },
    CompileBlockProbe {
        index: usize,
        content: String,
    },
    Evaluate {
        index: usize,
        mutated_source: String,
    },
    Log {
        text: String,
    },
    Finish {
        report: &'a Report,
    },
}

#[derive(Serialize)]
struct InstrumentedSource {
    index: usize,
    content: String,
}

struct Host {
    input: BufReader<io::Stdin>,
    output: io::Stdout,
}

impl Host {
    fn send(&mut self, request: Request<'_>) -> io::Result<()> {
        serde_json::to_writer(&mut self.output, &request)?;
        writeln!(self.output)?;
        self.output.flush()
    }

    fn call<T: DeserializeOwned>(&mut self, request: Request<'_>) -> io::Result<T> {
        self.send(request)?;
        let mut reply = String::new();
        self.input.read_line(&mut reply)?;
        Ok(serde_json::from_str(&reply)?)
    }
}

fn log_result(host: &mut Host, label: &str, result: &RunResult) -> io::Result<()> {
    host.send(Request::Log {
        text: format!("{label}: {:?}", result.outcome),
    })?;
    if let Some(details) = &result.details {
        host.send(Request::Log {
            text: details.clone(),
        })?;
    }
    Ok(())
}

fn probe_blocks(
    host: &mut Host,
    index: usize,
    source: &Source,
    blocks: &[&discovery::Mutation<'_>],
    selector: &str,
    compiled: &mut HashSet<String>,
) -> io::Result<()> {
    if blocks.is_empty() {
        return Ok(());
    }
    let result: RunResult = host.call(Request::CompileBlockProbe {
        index,
        content: discovery::instrument_blocks(&source.content, blocks, selector),
    })?;
    let ids = blocks
        .iter()
        .map(|block| block.id.as_str())
        .collect::<Vec<_>>()
        .join(" ");
    log_result(
        host,
        &format!("Block probe {} [{ids}]", source.path),
        &result,
    )?;
    if matches!(result.outcome, Outcome::Passed) {
        compiled.extend(blocks.iter().map(|block| block.id.clone()));
    }
    if matches!(result.outcome, Outcome::BuildFailed) && blocks.len() > 1 {
        let (left, right) = blocks.split_at(blocks.len() / 2);
        probe_blocks(host, index, source, left, selector, compiled)?;
        probe_blocks(host, index, source, right, selector, compiled)?;
    }
    Ok(())
}

fn apply_block_filter(
    mutations: &[discovery::Mutation<'_>],
    results: &mut [MutantResult],
    compiled: &HashSet<String>,
    uncertain: &HashSet<String>,
) {
    // All witnesses come from the same raw snapshot, including nested blocks
    // that may themselves be ignored by this pass.
    let witnesses: Vec<_> = mutations
        .iter()
        .zip(results.iter())
        .filter(|(mutation, result)| {
            !uncertain.contains(&mutation.id)
                && matches!(
                    result.raw_outcome.unwrap_or(result.result.outcome),
                    Outcome::Killed | Outcome::Survived
                )
        })
        .map(|(mutation, _)| mutation)
        .collect();
    for (mutation, result) in mutations.iter().zip(results) {
        if compiled.contains(&mutation.id)
            && !uncertain.contains(&mutation.id)
            && witnesses.iter().any(|witness| mutation.contains(witness))
        {
            result.raw_outcome.get_or_insert(result.result.outcome);
            result.result.outcome = Outcome::Ignored;
        }
    }
}

fn explicit_host_crash(result: &RunResult, stryker_compatibility: bool) -> Option<Outcome> {
    let confirmed = matches!(result.outcome, Outcome::RunnerError)
        && result.details.as_deref().is_some_and(|details| {
            details.lines().any(|line| {
                line.starts_with(
                    "The active test run was aborted. Reason: Test host process crashed",
                )
            })
        });
    confirmed.then_some(if stryker_compatibility {
        Outcome::TimedOut
    } else {
        Outcome::HostCrashed
    })
}

fn unassigned_local(details: &str) -> Option<&str> {
    let mut errors = details
        .lines()
        .filter_map(|line| line.split_once(": error "));
    let first = errors
        .next()?
        .1
        .split_once("CS0165: Use of unassigned local variable '")?
        .1;
    let (name, _) = first.split_once('\'')?;
    errors
        .all(|(_, error)| error.starts_with("CS0165:") && error.contains(&format!("'{name}'")))
        .then_some(name)
}

fn both_report_same_unassigned_local(group: &RunResult, isolated: &RunResult) -> bool {
    if !matches!(isolated.outcome, Outcome::BuildFailed) {
        return false;
    }
    match (
        group.details.as_deref().and_then(unassigned_local),
        isolated.details.as_deref().and_then(unassigned_local),
    ) {
        (Some(left), Some(right)) => left == right,
        _ => false,
    }
}

fn mixed_operator_rollback(details: &str) -> bool {
    let mut operator = false;
    let mut conditional = false;
    for (_, error) in details
        .lines()
        .filter_map(|line| line.split_once(": error "))
    {
        if error.starts_with("CS0019:") && error.contains("target-typed conditional expression") {
            operator = true;
        } else if error.starts_with("CS0173:") && error.contains("method group") {
            conditional = true;
        } else {
            return false;
        }
    }
    operator && conditional
}

fn only_missing_return(details: &str) -> bool {
    let mut codes = details
        .lines()
        .filter_map(|line| line.split_once(": error "))
        .map(|(_, code)| code);
    codes.next().is_some_and(|code| code.starts_with("CS0161:"))
        && codes.all(|code| code.starts_with("CS0161:"))
}

fn run(host: &mut Host) -> Result<Report, Box<dyn std::error::Error>> {
    let baseline = host.call(Request::Baseline)?;
    log_result(host, "Baseline", &baseline)?;
    let mut report = Report {
        baseline,
        mutants: Vec::new(),
        error: None,
    };
    if !matches!(report.baseline.outcome, Outcome::Passed) {
        return Ok(report);
    }

    let sources: Sources = host.call(Request::Sources)?;
    if !matches!(sources.result.outcome, Outcome::Passed) {
        log_result(host, "Source discovery", &sources.result)?;
        report.error = Some(sources.result);
        return Ok(report);
    }

    let mut parser = Parser::new();
    parser.set_language(&tree_sitter_c_sharp::LANGUAGE.into())?;
    let mut candidates = Vec::new();
    for source in &sources.paths {
        match discovery::discover(
            &mut parser,
            &source.path,
            &source.content,
            sources.stryker_discovery,
        ) {
            Ok(discovery) => candidates.push(discovery),
            Err(error) => {
                let result = RunResult {
                    outcome: Outcome::RunnerError,
                    details: Some(format!("{}: {error}", source.path)),
                };
                log_result(host, "Source discovery", &result)?;
                report.error = Some(result);
                return Ok(report);
            }
        }
    }
    let mut switched = false;
    if let Some(selector) = sources
        .selector
        .filter(|_| candidates.iter().all(|file| file.can_instrument))
    {
        let files: Vec<_> = sources
            .paths
            .iter()
            .zip(&candidates)
            .enumerate()
            .filter_map(|(index, (source, file))| {
                discovery::instrument(&source.content, &file.mutations, &selector)
                    .map(|content| InstrumentedSource { index, content })
            })
            .collect();
        if !files.is_empty() {
            switched = host.call(Request::Prepare { files })?;
        }
    }
    for (index, (source, file)) in sources.paths.iter().zip(candidates).enumerate() {
        let mut compiled = HashSet::new();
        let mut uncertain = HashSet::new();
        let first = report.mutants.len();
        if let Some(selector) = &sources.block_probe_selector {
            let blocks: Vec<_> = file
                .mutations
                .iter()
                .filter(|mutation| mutation.is_block())
                .collect();
            probe_blocks(host, index, source, &blocks, selector, &mut compiled)?;
            for (block, pattern, combined, isolated) in
                discovery::instrument_pattern_groups(&source.content, &file.mutations, selector)
            {
                let result = host.call(Request::CompileBlockProbe {
                    index,
                    content: combined,
                })?;
                log_result(
                    host,
                    &format!("Mixed block probe {} [{block} {pattern}]", source.path),
                    &result,
                )?;
                let mut retained = Vec::new();
                if matches!(result.outcome, Outcome::BuildFailed) {
                    let isolated: RunResult = host.call(Request::CompileBlockProbe {
                        index,
                        content: isolated,
                    })?;
                    log_result(
                        host,
                        &format!("Isolated pattern probe {} [{pattern}]", source.path),
                        &isolated,
                    )?;
                    if sources.stryker_compatibility
                        && both_report_same_unassigned_local(&result, &isolated)
                    {
                        retained.extend(
                            file.mutations
                                .iter()
                                .filter(|mutation| {
                                    mutation.preserves_assignment_on_removal
                                        && block.split_whitespace().any(|id| id == mutation.id)
                                        && compiled.contains(&mutation.id)
                                })
                                .map(|mutation| mutation.id.as_str()),
                        );
                        if !retained.is_empty() {
                            host.send(Request::Log {
                                text: format!("Retained mixed blocks [{}]", retained.join(" ")),
                            })?;
                        }
                    }
                }
                if !matches!(result.outcome, Outcome::Passed) {
                    let excluded: Vec<_> = block
                        .split_whitespace()
                        .filter(|id| !retained.contains(id))
                        .chain(std::iter::once(pattern))
                        .collect();
                    uncertain.extend(excluded.iter().map(|id| (*id).to_owned()));
                    host.send(Request::Log {
                        text: format!("Mixed group exclusions [{}]", excluded.join(" ")),
                    })?;
                }
            }
        }
        for mutant in &file.mutations {
            let switched_result = if switched && mutant.can_switch() {
                host.call(Request::EvaluateSwitched {
                    id: mutant.id.clone(),
                })?
            } else {
                None
            };
            let mut result: RunResult = match switched_result {
                Some(result) => result,
                None => host.call(Request::Evaluate {
                    index,
                    mutated_source: mutant.apply(&source.content),
                })?,
            };
            let mut raw_outcome = None;
            let mut raw_details = None;
            if sources.block_probe_selector.is_some()
                && (!mutant.is_block() || compiled.contains(&mutant.id))
                && !uncertain.contains(&mutant.id)
                && matches!(result.outcome, Outcome::BuildFailed)
                && result.details.as_deref().is_some_and(only_missing_return)
            {
                if let Some(content) = mutant.repair_missing_return(&source.content) {
                    let repaired: RunResult = host.call(Request::Evaluate {
                        index,
                        mutated_source: content,
                    })?;
                    log_result(
                        host,
                        &format!("Default return retry [{}]", mutant.id),
                        &repaired,
                    )?;
                    if matches!(repaired.outcome, Outcome::Passed | Outcome::TestFailed) {
                        raw_outcome = Some(result.outcome);
                        raw_details = result.details;
                        result = repaired;
                    }
                }
            }
            if let Some(reported) = explicit_host_crash(&result, sources.stryker_compatibility) {
                raw_outcome = Some(result.outcome);
                result.outcome = reported;
            }
            result.outcome = match result.outcome {
                Outcome::Passed => Outcome::Survived,
                Outcome::TestFailed => Outcome::Killed,
                outcome => outcome,
            };
            log_result(
                host,
                &format!(
                    "{} {}:{} {} → {}",
                    mutant.id, source.path, mutant.line, mutant.original, mutant.replacement
                ),
                &result,
            )?;
            report.mutants.push(MutantResult {
                id: mutant.id.clone(),
                path: source.path.clone(),
                line: mutant.line,
                original: mutant.original.to_owned(),
                replacement: mutant.replacement.to_string(),
                offset: mutant.offset,
                raw_outcome,
                raw_details,
                result,
            });
        }
        if sources.stryker_compatibility {
            if let Some(selector) = sources.block_probe_selector.as_deref() {
                let results = &mut report.mutants[first..];
                for (outer, child, content) in discovery::mixed_binary_probes(
                    &mut parser,
                    &source.content,
                    &file.mutations,
                    selector,
                ) {
                    if !matches!(results[child].result.outcome, Outcome::BuildFailed)
                        || !matches!(
                            results[outer].result.outcome,
                            Outcome::Killed | Outcome::Survived
                        )
                    {
                        continue;
                    }
                    let mixed: RunResult =
                        host.call(Request::CompileBlockProbe { index, content })?;
                    log_result(
                        host,
                        &format!(
                            "Mixed binary probe {} [{} {}]",
                            source.path, results[outer].id, results[child].id
                        ),
                        &mixed,
                    )?;
                    if matches!(mixed.outcome, Outcome::BuildFailed)
                        && mixed
                            .details
                            .as_deref()
                            .is_some_and(mixed_operator_rollback)
                    {
                        let outer = &mut results[outer];
                        outer.raw_outcome = Some(outer.result.outcome);
                        outer.raw_details = outer.result.details.take();
                        outer.result = mixed;
                    }
                }
            }
        }
        if sources.ignore_blocks {
            apply_block_filter(
                &file.mutations,
                &mut report.mutants[first..],
                &compiled,
                &uncertain,
            );
        }
    }
    let killed = report
        .mutants
        .iter()
        .filter(|mutant| matches!(mutant.result.outcome, Outcome::Killed))
        .count();
    let survived = report
        .mutants
        .iter()
        .filter(|mutant| matches!(mutant.result.outcome, Outcome::Survived))
        .count();
    host.send(Request::Log {
        text: format!(
            "Mutants: {}. Killed: {killed}. Survived: {survived}.",
            report.mutants.len()
        ),
    })?;
    Ok(report)
}

fn main() -> Result<(), Box<dyn std::error::Error>> {
    let mut host = Host {
        input: BufReader::new(io::stdin()),
        output: io::stdout(),
    };
    let report = run(&mut host)?;
    host.send(Request::Finish { report: &report })?;
    Ok(())
}

#[cfg(test)]
mod block_filter_tests {
    use super::*;

    #[test]
    fn only_confirmed_host_crashes_use_the_compatibility_timeout() {
        let crash = RunResult {
            outcome: Outcome::RunnerError,
            details: Some("The active test run was aborted. Reason: Test host process crashed : Stack overflow.".into()),
        };
        assert!(matches!(
            explicit_host_crash(&crash, true),
            Some(Outcome::TimedOut)
        ));
        assert!(matches!(
            explicit_host_crash(&crash, false),
            Some(Outcome::HostCrashed)
        ));
        let unknown = RunResult {
            outcome: Outcome::RunnerError,
            details: Some("Test Run Aborted.".into()),
        };
        assert!(explicit_host_crash(&unknown, true).is_none());
    }

    #[test]
    fn missing_return_retry_requires_a_compiler_error_and_no_other_compiler_error() {
        let missing = "A.cs(5,1): error CS0161: not all code paths return";
        assert!(only_missing_return(missing));
        assert!(!only_missing_return("CS0161 in ordinary command output"));
        assert!(!only_missing_return(&format!(
            "{missing}\nA.cs(5,1): error CS0177: unassigned out parameter"
        )));
    }

    #[test]
    fn block_filter_requires_a_compiled_block_and_a_certain_completed_child() {
        let source = "class C { void M() { Call(); } }";
        let mut parser = Parser::new();
        parser
            .set_language(&tree_sitter_c_sharp::LANGUAGE.into())
            .unwrap();
        let edits = discovery::discover(&mut parser, "C.cs", source, true)
            .unwrap()
            .mutations;
        assert_eq!(edits.len(), 2);
        let mut results: Vec<_> = edits
            .iter()
            .map(|edit| MutantResult {
                id: edit.id.clone(),
                path: "C.cs".to_owned(),
                line: edit.line,
                original: edit.original.to_owned(),
                replacement: edit.replacement.to_string(),
                offset: edit.offset,
                raw_outcome: None,
                raw_details: None,
                result: RunResult {
                    outcome: Outcome::Killed,
                    details: None,
                },
            })
            .collect();

        let compiled = HashSet::from([edits[0].id.clone()]);
        let uncertain = HashSet::from([edits[1].id.clone()]);
        apply_block_filter(&edits, &mut results, &compiled, &uncertain);
        assert!(matches!(results[0].result.outcome, Outcome::Killed));
        apply_block_filter(&edits, &mut results, &HashSet::new(), &HashSet::new());
        assert!(matches!(results[0].result.outcome, Outcome::Killed));
        apply_block_filter(&edits, &mut results, &compiled, &HashSet::new());
        assert!(matches!(results[0].result.outcome, Outcome::Ignored));
        assert!(matches!(results[0].raw_outcome, Some(Outcome::Killed)));
        assert!(matches!(results[1].result.outcome, Outcome::Killed));
    }
}

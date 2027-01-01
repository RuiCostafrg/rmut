mod discovery;

use discovery::Mutation;
use serde::{de::DeserializeOwned, Deserialize, Serialize};
use std::collections::HashMap;
use std::io::{self, BufRead, BufReader, Write};
use std::ops::Range;
use tree_sitter::Parser;

#[derive(Clone, Copy, Debug, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
enum Outcome {
    Passed,
    TestFailed,
    Killed,
    Survived,
    Ignored,
    BuildFailed,
    TimedOut,
    RunnerError,
    NoCoverage,
}

#[derive(Deserialize, Serialize)]
struct RunResult {
    outcome: Outcome,
    details: Option<String>,
}

#[derive(Deserialize)]
struct BaselineReply {
    result: RunResult,
    deferred: bool,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Source {
    path: String,
    content: String,
    active_content: Option<String>,
    /// Why no mutant of this file is tested.
    #[serde(default)]
    skipped: Option<String>,
    /// The errors of the mutants that do not compile, by ID, when the host knows them already.
    #[serde(default)]
    failures: Option<HashMap<String, String>>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Sources {
    result: RunResult,
    paths: Vec<Source>,
    selector: Option<String>,
    switched_cache: bool,
    #[serde(default)]
    cache_selector: bool,
    #[serde(default)]
    switched_workers: usize,
    #[serde(default)]
    stryker_discovery: bool,
    #[serde(default)]
    announce_mutants: bool,
}

#[derive(Serialize)]
struct MutantResult {
    id: String,
    path: String,
    line: usize,
    original: String,
    replacement: String,
    offset: usize,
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
    ValidateBaseline,
    Sources,
    ReuseSwitched {
        ids: Vec<String>,
    },
    Prepare {
        files: Vec<InstrumentedSource>,
    },
    EvaluateSwitchedBatch {
        ids: Vec<String>,
    },
    EvaluateSwitched {
        id: String,
    },
    Announce {
        id: &'a str,
        index: usize,
        edit: discovery::SourceEdit,
    },
    Evaluate {
        id: String,
        index: usize,
        edit: discovery::SourceEdit,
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

/// Discovery orders edits by start. Limit each containment check to possible
/// children, and remember the result before sorting blocks by size.
fn mark_nested_edits(mutations: &mut [Mutation<'_>]) {
    debug_assert!(mutations.is_sorted_by_key(|m| m.range().start));
    for i in 0..mutations.len() {
        let mutant = &mutations[i];
        if !mutant.removes_block() {
            continue;
        }
        let block = mutant.range();
        let first = mutations.partition_point(|m| m.range().start < block.start);
        let nested = mutations[first..]
            .iter()
            .take_while(|m| m.range().start <= block.end)
            .any(|m| m.range().end <= block.end && m.id != mutant.id);
        if let discovery::Replacement::Block {
            probably_ignored, ..
        } = &mut mutations[i].replacement
        {
            *probably_ignored = nested;
        }
    }
}

/// The stable block sort leaves non-block edits in source order. Tested blocks
/// follow in size order, so search them separately to preserve the first reason.
fn first_tested_inside(
    tested: &[(Range<usize>, String)],
    non_blocks: usize,
    block: Range<usize>,
) -> Option<&str> {
    let (edits, blocks) = tested.split_at(non_blocks);
    let first = edits.partition_point(|(range, _)| range.start < block.start);
    edits[first..]
        .iter()
        .take_while(|(range, _)| range.start <= block.end)
        .chain(blocks)
        .find(|(range, _)| block.start <= range.start && range.end <= block.end)
        .map(|(_, reason)| reason.as_str())
}

fn run(host: &mut Host) -> Result<Report, Box<dyn std::error::Error>> {
    let baseline: BaselineReply = host.call(Request::Baseline)?;
    if !baseline.deferred {
        log_result(host, "Baseline", &baseline.result)?;
    }
    let mut report = Report {
        baseline: baseline.result,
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
            source.active_content.as_deref().unwrap_or(&source.content),
            sources.stryker_discovery,
            sources.selector.is_some(),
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
    let mut reused: Option<HashMap<String, RunResult>> = None;
    if sources.switched_cache {
        let ids: Vec<_> = candidates
            .iter()
            .zip(&sources.paths)
            .filter(|(_, source)| source.skipped.is_none())
            .flat_map(|(file, _)| file.mutations.iter().map(|mutant| mutant.id.clone()))
            .collect();
        if !ids.is_empty() {
            reused = host.call(Request::ReuseSwitched { ids })?;
        }
    }
    let mut switched = false;
    if let Some(selector) = sources.selector.filter(|_| {
        reused.is_none()
            && candidates
                .iter()
                .zip(&sources.paths)
                .all(|(file, source)| file.can_instrument || source.skipped.is_some())
    }) {
        let files: Vec<_> = sources
            .paths
            .iter()
            .zip(&candidates)
            .enumerate()
            .filter(|(_, (source, _))| source.skipped.is_none())
            .filter_map(|(index, (source, file))| {
                discovery::instrument(
                    &source.content,
                    &file.mutations,
                    &selector,
                    sources.cache_selector.then_some(index),
                )
                .map(|content| InstrumentedSource { index, content })
            })
            .collect();
        if !files.is_empty() {
            switched = host.call(Request::Prepare { files })?;
        }
    }
    if baseline.deferred {
        let validated: Option<RunResult> = host.call(Request::ValidateBaseline)?;
        report.baseline =
            validated.ok_or_else(|| io::Error::other("Deferred baseline was not validated"))?;
        if !matches!(report.baseline.outcome, Outcome::Passed) {
            return Ok(report);
        }
    }
    if sources.stryker_discovery
        && (sources.announce_mutants || (switched && sources.switched_workers == 2))
    {
        for (file, source) in candidates.iter_mut().zip(&sources.paths) {
            if source.skipped.is_none() {
                mark_nested_edits(&mut file.mutations);
            }
        }
    }
    let mut parallel = HashMap::new();
    if switched && sources.switched_workers == 2 {
        let ids: Vec<_> = candidates
            .iter()
            .zip(&sources.paths)
            .filter(|(_, source)| source.skipped.is_none())
            .flat_map(|(file, _)| {
                file.mutations
                    .iter()
                    .filter(|mutant| mutant.can_switch() && !mutant.probably_ignored())
            })
            .map(|mutant| mutant.id.clone())
            .collect();
        for batch in ids.chunks_exact(2) {
            let results: Vec<Option<RunResult>> = host.call(Request::EvaluateSwitchedBatch {
                ids: batch.to_vec(),
            })?;
            if results.len() != batch.len() {
                return Err(io::Error::other("Invalid switched batch result count").into());
            }
            parallel.extend(batch.iter().cloned().zip(results));
        }
    }
    for file in &mut candidates {
        // Inner blocks come before the blocks around them, and every other mutant before both.
        file.mutations.sort_by_key(|mutant| {
            let size = mutant.range().len();
            if mutant.removes_block() {
                size
            } else {
                0
            }
        });
    }
    if sources.announce_mutants {
        for (index, (source, file)) in sources.paths.iter().zip(&candidates).enumerate() {
            if source.skipped.is_some() {
                continue;
            }
            for mutant in &file.mutations {
                if !mutant.probably_ignored() {
                    host.send(Request::Announce {
                        id: &mutant.id,
                        index,
                        edit: mutant.edit(&source.content),
                    })?;
                }
            }
        }
    }
    for (index, (source, file)) in sources.paths.iter().zip(candidates).enumerate() {
        let first = report.mutants.len();
        let mut tested = Vec::new();
        let mut non_blocks = 0;
        for mutant in file.mutations {
            let range = mutant.range();
            // Stryker.NET does not test the removal of a block when it tests a mutant inside it.
            let inner = if mutant.removes_block() {
                first_tested_inside(&tested, non_blocks, range.clone())
            } else {
                None
            };
            let failure = source
                .failures
                .as_ref()
                .and_then(|failures| failures.get(&mutant.id));
            let switched_result = if let Some(errors) = failure {
                Some(RunResult {
                    outcome: Outcome::BuildFailed,
                    details: Some(errors.clone()),
                })
            } else if source.skipped.is_some() {
                Some(RunResult {
                    outcome: Outcome::Ignored,
                    details: source.skipped.clone(),
                })
            } else if let Some(inner) = inner {
                Some(RunResult {
                    outcome: Outcome::Ignored,
                    details: Some(inner.to_owned()),
                })
            } else if let Some(outcomes) = reused.as_mut() {
                host.send(Request::Log {
                    text: format!("Reused outcome {}", mutant.id),
                })?;
                Some(outcomes.remove(&mutant.id).ok_or_else(|| {
                    io::Error::new(
                        io::ErrorKind::InvalidData,
                        "Missing reused mutation outcome",
                    )
                })?)
            } else if let Some(result) = parallel.remove(&mutant.id) {
                result
            } else if switched && mutant.can_switch() {
                host.call(Request::EvaluateSwitched {
                    id: mutant.id.clone(),
                })?
            } else {
                None
            };
            let mut result: RunResult = match switched_result {
                Some(result) => result,
                None => host.call(Request::Evaluate {
                    id: mutant.id.clone(),
                    index,
                    edit: mutant.edit(&source.content),
                })?,
            };
            result.outcome = match result.outcome {
                Outcome::Passed => Outcome::Survived,
                Outcome::TestFailed => Outcome::Killed,
                outcome => outcome,
            };
            if sources.stryker_discovery
                && matches!(
                    result.outcome,
                    Outcome::Killed | Outcome::Survived | Outcome::TimedOut | Outcome::NoCoverage
                )
            {
                // The same blocks are left out with and without coverage.
                let reason = match result.outcome {
                    Outcome::NoCoverage => "No test reaches a mutant inside this block",
                    _ => "A mutant inside this block was tested",
                };
                if !mutant.removes_block() {
                    debug_assert_eq!(non_blocks, tested.len());
                    non_blocks += 1;
                }
                tested.push((range, format!("{reason}: {}", mutant.id)));
            }
            // The host reports skipped files once for all of them.
            if source.skipped.is_none() {
                log_result(
                    host,
                    &format!(
                        "{} {}:{} {} → {}",
                        mutant.id,
                        source.path,
                        mutant.line,
                        mutant.original,
                        mutant.replacement.text()
                    ),
                    &result,
                )?;
            }
            report.mutants.push(MutantResult {
                id: mutant.id,
                path: source.path.clone(),
                line: mutant.line,
                original: mutant.original.to_owned(),
                replacement: mutant.replacement.text().to_owned(),
                offset: mutant.offset,
                result,
            });
        }
        report.mutants[first..].sort_by_key(|mutant| mutant.offset);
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
    let uncovered = report
        .mutants
        .iter()
        .filter(|mutant| matches!(mutant.result.outcome, Outcome::NoCoverage))
        .count();
    let uncovered = if uncovered == 0 {
        String::new()
    } else {
        format!(" Reached by no test: {uncovered}.")
    };
    host.send(Request::Log {
        text: format!(
            "Mutants: {}. Killed: {killed}. Survived: {survived}.{uncovered}",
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
mod tests {
    use super::Sources;

    #[test]
    fn block_predictions_match_full_scan_before_reordering() {
        let source = "class C { int A(int x) { if (x > 1) { return x + 1; } return x; } int B() { return 1; } void D() { } }";
        let mut parser = tree_sitter::Parser::new();
        parser
            .set_language(&tree_sitter_c_sharp::LANGUAGE.into())
            .unwrap();
        let mut mutations =
            super::discovery::discover(&mut parser, "C.cs", source, source, true, true)
                .unwrap()
                .mutations;
        super::mark_nested_edits(&mut mutations);
        assert!(mutations.iter().any(|m| m.probably_ignored()));
        assert!(mutations
            .iter()
            .any(|m| m.removes_block() && !m.probably_ignored()));
        for m in &mutations {
            let expected = m.removes_block()
                && mutations.iter().any(|other| {
                    m.id != other.id
                        && m.range().start <= other.range().start
                        && other.range().end <= m.range().end
                });
            assert_eq!(m.probably_ignored(), expected);
        }
    }

    #[test]
    fn tested_blocks_keep_the_first_matching_reason() {
        let tested: [(_, String); 7] = [
            (1..3, "before".into()),
            (4..15, "overlap".into()),
            (4..6, "no coverage".into()),
            (5..7, "tested".into()),
            (30..31, "after".into()),
            (20..22, "small block".into()),
            (16..19, "earlier block".into()),
        ];
        for start in 0..=32 {
            for end in start..=32 {
                let expected = tested
                    .iter()
                    .find(|(range, _)| start <= range.start && range.end <= end)
                    .map(|(_, reason)| reason.as_str());
                assert_eq!(super::first_tested_inside(&tested, 5, start..end), expected);
            }
        }
    }

    #[test]
    fn reads_switched_cache_flag_from_managed_sources_reply() {
        let reply = r#"{"result":{"outcome":"passed","details":null},"paths":[],"selector":null,"switchedCache":true}"#;
        let sources: Sources = serde_json::from_str(reply).unwrap();
        assert!(sources.switched_cache);
        assert!(!sources.cache_selector);
    }
}

mod discovery;

use serde::{de::DeserializeOwned, Deserialize, Serialize};
use std::collections::HashMap;
use std::io::{self, BufRead, BufReader, Write};
use tree_sitter::Parser;

#[derive(Clone, Copy, Debug, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
enum Outcome {
    Passed,
    TestFailed,
    Killed,
    Ignored,
    Survived,
    NoCoverage,
    BuildFailed,
    TimedOut,
    RunnerError,
}

#[derive(Deserialize, Serialize)]
struct RunResult {
    outcome: Outcome,
    details: Option<String>,
}

#[derive(Deserialize)]
struct CoveragePlan {
    ids: Vec<String>,
    queue: bool,
}

#[derive(Deserialize)]
struct BaselineReply {
    result: RunResult,
    deferred: bool,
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
    switched_cache: bool,
    #[serde(default)]
    switched_workers: usize,
    #[serde(default)]
    selector_guard_sources: Option<Vec<String>>,
    #[serde(default)]
    all_operators: bool,
    #[serde(default)]
    attribute_coverage: bool,
    #[serde(default)]
    include_relational_reversals: bool,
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
    CoverageBatchIds,
    EvaluateSwitchedBatch {
        ids: Vec<String>,
    },
    EvaluateSwitched {
        id: String,
        prepare_next: bool,
    },
    Evaluate {
        id: String,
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
            sources.all_operators,
            sources.include_relational_reversals,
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
    if sources.switched_cache && !sources.all_operators {
        let ids: Vec<_> = candidates
            .iter()
            .flat_map(|file| file.mutations.iter().map(|mutant| mutant.id.clone()))
            .collect();
        if !ids.is_empty() {
            reused = host.call(Request::ReuseSwitched { ids })?;
        }
    }
    let mut switched = false;
    if let Some(selector) = sources.selector.filter(|_| {
        reused.is_none()
            && candidates.iter().all(|file| file.can_instrument)
            && sources
                .selector_guard_sources
                .as_deref()
                .unwrap_or_default()
                .iter()
                .all(|source| discovery::allows_selector(&mut parser, source))
    }) {
        let files: Vec<_> = sources
            .paths
            .iter()
            .zip(&candidates)
            .enumerate()
            .filter_map(|(index, (source, file))| {
                discovery::instrument(
                    &source.content,
                    &file.mutations,
                    &selector,
                    sources.attribute_coverage,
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
    let mut parallel = HashMap::new();
    if switched && sources.switched_workers == 2 {
        let plan: Option<CoveragePlan> = if sources.attribute_coverage {
            Some(host.call(Request::CoverageBatchIds)?)
        } else {
            None
        };
        let queue = plan.as_ref().is_some_and(|p| p.queue);
        let ids: Vec<_> = candidates
            .iter()
            .flat_map(|file| file.mutations.iter().filter(|mutant| {
                mutant.can_switch()
                    && plan.as_ref().is_none_or(|p| queue || p.ids.contains(&mutant.id))
                    // A block with an enclosed edit may later receive a witness.
                    && !(sources.all_operators && mutant.block && file.mutations.iter().any(|other| {
                        other.id != mutant.id && other.offset >= mutant.offset
                            && other.offset + other.original.encode_utf16().count()
                                <= mutant.offset + mutant.original.encode_utf16().count()
                    }))
            }))
            .map(|mutant| mutant.id.clone())
            .collect();
        // Bound each protocol reply. A validated queue includes the final
        // unpaired edit so full-suite verification can overlap filtered runs.
        let count = if queue { ids.len() } else { ids.len() / 2 * 2 };
        for batch in ids[..count].chunks(if queue { 64 } else { 2 }) {
            let results: Vec<Option<RunResult>> = host.call(Request::EvaluateSwitchedBatch {
                ids: batch.to_vec(),
            })?;
            if results.len() != batch.len() {
                return Err(io::Error::other("Invalid switched batch result count").into());
            }
            parallel.extend(batch.iter().cloned().zip(results));
        }
    }
    for (index, (source, mut file)) in sources.paths.iter().zip(candidates).enumerate() {
        if sources.all_operators {
            file.mutations
                .sort_by_key(|mutant| (mutant.block, mutant.original.len()));
        }
        let mut executed: Vec<(usize, usize, String)> = Vec::new();
        let mut mutations = file.mutations.into_iter().peekable();
        while let Some(mutant) = mutations.next() {
            let end = mutant.offset + mutant.original.encode_utf16().count();
            let witness = mutant
                .block
                .then(|| {
                    executed
                        .iter()
                        .find(|(start, stop, _)| mutant.offset <= *start && *stop <= end)
                })
                .flatten();
            let switched_result = if let Some((_, _, id)) = witness {
                Some(RunResult {
                    outcome: Outcome::Ignored,
                    details: Some(format!("Enclosed executable mutant: {id}")),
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
                    prepare_next: mutations.peek().is_some_and(|next| next.can_switch()),
                })?
            } else {
                None
            };
            let mut result: RunResult = match switched_result {
                Some(result) => result,
                None => host.call(Request::Evaluate {
                    id: mutant.id.clone(),
                    index,
                    mutated_source: mutant.apply(&source.content),
                })?,
            };
            result.outcome = match result.outcome {
                Outcome::Passed => Outcome::Survived,
                Outcome::TestFailed => Outcome::Killed,
                outcome => outcome,
            };
            if sources.all_operators
                && matches!(
                    result.outcome,
                    Outcome::Killed | Outcome::Survived | Outcome::NoCoverage
                )
            {
                executed.push((mutant.offset, end, mutant.id.clone()));
            }
            log_result(
                host,
                &format!(
                    "{} {}:{} {} → {}",
                    mutant.id, source.path, mutant.line, mutant.original, mutant.replacement
                ),
                &result,
            )?;
            report.mutants.push(MutantResult {
                id: mutant.id,
                path: source.path.clone(),
                line: mutant.line,
                original: mutant.original.to_owned(),
                replacement: mutant.replacement.into_owned(),
                offset: mutant.offset,
                result,
            });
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
    let uncovered = report
        .mutants
        .iter()
        .filter(|mutant| matches!(mutant.result.outcome, Outcome::NoCoverage))
        .count();
    if uncovered > 0 {
        host.send(Request::Log {
            text: format!("Uncovered: {uncovered}."),
        })?;
    }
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
mod tests {
    use super::Sources;

    #[test]
    fn reads_switched_cache_flag_from_managed_sources_reply() {
        let reply = r#"{"result":{"outcome":"passed","details":null},"paths":[],"selector":null,"switchedCache":true}"#;
        let sources: Sources = serde_json::from_str(reply).unwrap();
        assert!(sources.switched_cache);
    }
}

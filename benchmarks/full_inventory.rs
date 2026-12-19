mod discovery;

use serde::Deserialize;
use serde_json::{json, Value};
use std::io::{self, BufRead, Write};

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Source {
    path: String,
    content: String,
    active_content: Option<String>,
}

fn request(input: &mut impl BufRead, request: Value) -> Value {
    println!("{request}");
    io::stdout().flush().unwrap();
    let mut line = String::new();
    input.read_line(&mut line).unwrap();
    serde_json::from_str(&line).unwrap()
}

fn main() -> Result<(), Box<dyn std::error::Error>> {
    let mut input = io::stdin().lock();
    let baseline = request(&mut input, json!({"command": "baseline"}));
    assert_eq!(baseline["outcome"], "passed", "{baseline}");
    let sources = request(&mut input, json!({"command": "sources"}));
    assert_eq!(sources["result"]["outcome"], "passed", "{sources}");
    let sources: Vec<Source> = serde_json::from_value(sources["paths"].clone())?;
    let mut parser = tree_sitter::Parser::new();
    parser.set_language(&tree_sitter_c_sharp::LANGUAGE.into())?;
    let output = std::env::var_os("RMUT_DISCOVERY_INVENTORY");
    let selected_files: Option<Vec<String>> = match std::env::var_os("RMUT_OUTCOME_FILES") {
        Some(path) => Some(serde_json::from_reader(std::fs::File::open(path)?)?),
        None => None,
    };
    let checkpoint = std::env::var_os("RMUT_OUTCOME_CHECKPOINT");
    let mut prior = std::collections::HashMap::new();
    if let Some(path) = &checkpoint {
        if std::path::Path::new(path).exists() {
            for line in io::BufReader::new(std::fs::File::open(path)?).lines() {
                let row: Value = serde_json::from_str(&line?)?;
                let id = row["id"].as_str().ok_or_else(|| io::Error::other("Missing checkpoint edit ID"))?;
                if prior.insert(id.to_owned(), row).is_some() {
                    return Err(io::Error::other("Duplicate checkpoint edit ID").into());
                }
            }
        }
    }
    let mut journal = checkpoint.map(|path| {
        std::fs::OpenOptions::new().create(true).append(true).open(path)
    }).transpose()?;
    let mut inventory = Vec::new();
    let mut outcomes = Vec::new();
    for (index, source) in sources.iter().enumerate() {
        if selected_files.as_ref().is_some_and(|files| !files.contains(&source.path)) {
            continue;
        }
        let mut discovery = discovery::discover(
            &mut parser,
            &source.path,
            &source.content,
            source.active_content.as_deref().unwrap_or(&source.content),
            true,
        ).map_err(|error| io::Error::other(format!("{}: {error}", source.path)))?;
        if output.is_none() {
            // Complete enclosed edits before considering the block that covers
            // them. Only an observed test result proves the edit compiled.
            discovery.mutations.sort_by_key(|mutant| (mutant.is_block(), mutant.original.len()));
        }
        let mut executed = Vec::new();
        for mutant in discovery.mutations {
            if output.is_some() {
                inventory.push(json!({
                    "path": source.path, "offset": mutant.offset,
                    "original": mutant.original, "replacement": mutant.replacement,
                }));
                continue;
            }

            let end = mutant.offset + mutant.original.encode_utf16().count();
            let covered_by = mutant.is_block().then(|| {
                executed.iter().find(|(start, stop, _)| mutant.offset <= *start && *stop <= end)
            }).flatten();
            let resumed = prior.remove(&mutant.id);
            let result = if let Some(row) = &resumed {
                row.clone()
            } else {
                if let Some((_, _, witness)) = covered_by {
                    // Evaluate the reported deletion itself. The executable edit
                    // can supply an epilogue for a whole value-returning body.
                    let mut remaining = mutant.offset;
                    let start = source.content.char_indices().find_map(|(index, ch)| {
                        if remaining == 0 {
                            return Some(index);
                        }
                        remaining -= ch.len_utf16();
                        None
                    }).expect("Block start must be a source position");
                    let stop = start + mutant.original.len();
                    assert_eq!(&source.content[start..stop], mutant.original);
                    let edited = format!("{}{}{}", &source.content[..start],
                                         mutant.replacement, &source.content[stop..]);
                    let build = request(&mut input, json!({
                        "command": "evaluate", "index": index,
                        "mutatedSource": edited, "compileOnly": true,
                    }));
                    if build["outcome"] == "passed" {
                        json!({
                            "outcome": "ignored",
                            "details": format!("Direct build passed; enclosed executable mutant: {witness}")
                        })
                    } else {
                        build
                    }
                } else {
                    request(&mut input, json!({
                        "command": "evaluate", "index": index,
                        "mutatedSource": mutant.apply(&source.content),
                    }))
                }
            };
            let outcome = match result["outcome"].as_str() {
                Some("passed") => "survived",
                Some("testFailed") => "killed",
                Some(outcome) => outcome,
                None => return Err(io::Error::other("Invalid mutation evaluation response").into()),
            };
            if matches!(outcome, "survived" | "killed") {
                executed.push((mutant.offset, end, mutant.id.clone()));
            }
            let row = json!({
                "id": mutant.id, "path": source.path, "line": mutant.line,
                "original": mutant.original, "replacement": mutant.replacement,
                "outcome": outcome, "details": result["details"],
            });
            if resumed.is_none() {
                if let Some(journal) = &mut journal {
                    serde_json::to_writer(&mut *journal, &row)?;
                    writeln!(journal)?;
                    journal.flush()?;
                }
            }
            outcomes.push(row);
        }
    }
    if !prior.is_empty() {
        return Err(io::Error::other("Checkpoint contains edits outside the current work").into());
    }
    if let Some(output) = output {
        serde_json::to_writer(std::fs::File::create(output)?, &inventory)?;
    }
    println!("{}", json!({
        "command": "finish",
        "report": { "baseline": baseline, "mutants": outcomes },
    }));
    Ok(())
}

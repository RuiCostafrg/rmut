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

fn request(input: &mut impl BufRead, command: &str) -> Value {
    println!("{}", json!({ "command": command }));
    io::stdout().flush().unwrap();
    let mut line = String::new();
    input.read_line(&mut line).unwrap();
    serde_json::from_str(&line).unwrap()
}

fn main() -> Result<(), Box<dyn std::error::Error>> {
    let mut input = io::stdin().lock();
    let baseline = request(&mut input, "baseline");
    assert_eq!(baseline["outcome"], "passed", "{baseline}");
    let sources = request(&mut input, "sources");
    assert_eq!(sources["result"]["outcome"], "passed", "{sources}");
    let sources: Vec<Source> = serde_json::from_value(sources["paths"].clone())?;
    let mut parser = tree_sitter::Parser::new();
    parser.set_language(&tree_sitter_c_sharp::LANGUAGE.into())?;
    let mut inventory = Vec::new();
    for source in &sources {
        let discovery = discovery::discover(
            &mut parser,
            &source.path,
            &source.content,
            source.active_content.as_deref().unwrap_or(&source.content),
            true,
        ).map_err(|error| io::Error::other(format!("{}: {error}", source.path)))?;
        for mutant in discovery.mutations {
            inventory.push(json!({
                "path": source.path, "offset": mutant.offset,
                "original": mutant.original, "replacement": mutant.replacement,
            }));
        }
    }
    let output = std::env::var("RMUT_DISCOVERY_INVENTORY")?;
    serde_json::to_writer(std::fs::File::create(output)?, &inventory)?;
    println!("{}", json!({
        "command": "finish",
        "report": { "baseline": baseline, "mutants": [] },
    }));
    Ok(())
}

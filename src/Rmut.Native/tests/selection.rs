use serde_json::{json, Value};
use std::io::{BufRead, BufReader, Write};
use std::process::{Command, Stdio};

fn replay(enabled: bool, staged: bool, reject: bool) -> (Vec<usize>, Value) {
    let mut child = Command::new(env!("CARGO_BIN_EXE_rmut-native"))
        .env("RMUT_MEMORY_EDITS", if enabled { "1" } else { "0" })
        .env("RMUT_WARM_SELECTED", "1")
        .env("RMUT_STAGE_SELECTED", if staged { "1" } else { "0" })
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .spawn()
        .unwrap();
    let mut input = child.stdin.take().unwrap();
    let mut released = false;
    let mut order = Vec::new();
    let passed = json!({"outcome": "passed"});
    let paths: Vec<_> = (0..4).map(|i| json!({
        "path": format!("C{i}.cs"),
        "selected": i % 2 == 1,
        "content": format!("class C{i} {{ void Fail() => throw new System.Exception(\"first\"); void Again() => throw new System.Exception(\"second\"); }}")
    })).collect();
    for line in BufReader::new(child.stdout.take().unwrap()).lines() {
        let request: Value = serde_json::from_str(&line.unwrap()).unwrap();
        let reply = match request["command"].as_str().unwrap() {
            "log" => continue,
            "baseline" => passed.clone(),
            "sources" => json!({"result": passed, "paths": paths, "selector": "RMUT_SWITCH",
                                "strykerDiscovery": true, "switchedWorkers": 2}),
            "prepare" => json!({"ready": true}),
            "evaluate" => {
                assert_eq!(request["compileOnly"], true);
                order.push(request["index"].as_u64().unwrap() as usize);
                if reject && order.len() == 2 {
                    json!({"outcome": "buildFailed"})
                } else {
                    passed.clone()
                }
            }
            "releaseCompiler" => {
                assert!(staged && !released);
                assert_eq!(order, [1, 1, 3, 3]);
                released = true;
                continue;
            }
            "evaluateSwitched" if reject && request["ids"].as_array().unwrap().len() == 1 => {
                assert_eq!(staged, released);
                json!([passed])
            }
            "evaluateSwitched" => {
                assert_eq!(staged, released);
                assert_eq!(request["ids"].as_array().unwrap().len(), 2);
                json!([passed, {"outcome": "testFailed"}])
            }
            "finish" => {
                assert!(child.wait().unwrap().success());
                return (order, request["report"].clone());
            }
            _ => panic!("unexpected request {request}"),
        };
        writeln!(input, "{reply}").unwrap();
    }
    panic!("missing report");
}

#[test]
fn selected_suites_move_ahead_of_classification_without_changing_report_order_or_filtering() {
    let (original, control) = replay(false, false, false);
    let (scheduled, report) = replay(true, false, false);
    assert_eq!(original, [0, 0, 1, 1, 2, 2, 3, 3]);
    assert_eq!(scheduled, [1, 1, 3, 3, 0, 0, 2, 2]);
    assert_eq!(report, control);
    assert_eq!(report["mutants"][0]["outcome"], "ignored");
    assert_eq!(report["mutants"][3]["outcome"], "killed");
}

#[test]
fn staged_compiles_keep_rejections_attached_to_their_edits() {
    for reject in [false, true] {
        let control = replay(true, false, reject);
        let staged = replay(true, true, reject);
        assert_eq!(staged, control);
        if reject {
            assert_eq!(staged.1["mutants"][3]["outcome"], "buildFailed");
        }
    }
}

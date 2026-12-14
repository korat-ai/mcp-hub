use serde_json::{Value, json};
use std::{
    io::{self, BufRead, Write},
    path::{Path, PathBuf},
    time::Duration,
};

fn main() -> io::Result<()> {
    // A local marker lets the smoke test distinguish spawn, clean EOF, and no spawn.
    let mut args = std::env::args_os().skip(1);
    let marker = args.next().expect("synthetic marker required");
    let mode = args.next();
    let hang_on_close = mode.as_deref().is_some_and(|arg| arg == "--hang-on-close");
    let gate = mode
        .as_deref()
        .filter(|arg| *arg == "--gate-stdin")
        .map(|_| PathBuf::from(args.next().expect("synthetic stdin gate path required")));
    assert!(std::env::var_os("KORAT_RUST_PUBLISHER_BEARER").is_none());
    std::fs::write(&marker, std::process::id().to_string())?;
    handle_mcp(gate.as_deref())?;
    if hang_on_close {
        loop {
            std::thread::park();
        }
    }
    std::fs::write(marker, "closed")?;
    Ok(())
}

fn handle_mcp(mut gate: Option<&Path>) -> io::Result<()> {
    let mut stdout = io::stdout().lock();
    for line in io::stdin().lock().lines() {
        let message: Value = serde_json::from_str(&line?)?;
        let Some(id) = message.get("id") else {
            continue;
        };
        let result = match message.get("method").and_then(Value::as_str) {
            Some("initialize") => json!({
                "protocolVersion": "2025-03-26", "capabilities": {"tools": {}},
                "serverInfo": {"name": "synthetic-runbooks", "version": "1.0.0"}
            }),
            Some("tools/list") => json!({
                "tools": [{
                    "name": "read_rollback",
                    "inputSchema": {"type": "object", "additionalProperties": false},
                    "annotations": {"readOnlyHint": true}
                }]
            }),
            Some("tools/call") if message["params"]["name"] == "read_rollback" => {
                json!({"content":[{"type":"text","text":"Release rollback — synthetic checklist"}]})
            }
            _ => {
                writeln!(
                    stdout,
                    "{}",
                    json!({
                        "jsonrpc": "2.0", "id": id, "error": {"code": -32601, "message": "Method not found"}
                    })
                )?;
                stdout.flush()?;
                continue;
            }
        };
        writeln!(
            stdout,
            "{}",
            json!({"jsonrpc":"2.0", "id":id, "result":result})
        )?;
        stdout.flush()?;
        if let Some(gate) = gate.take() {
            wait_for_stdin_gate(&mut stdout, gate)?;
        }
    }
    Ok(())
}

fn wait_for_stdin_gate(stdout: &mut impl Write, gate: &Path) -> io::Result<()> {
    for count in 0.. {
        if gate.exists() {
            break;
        }
        writeln!(
            stdout,
            "{}",
            json!({
                "jsonrpc": "2.0", "method": "notifications/message",
                "params": {"level": "info", "data": {"gated": count}}
            })
        )?;
        stdout.flush()?;
        std::thread::sleep(Duration::from_millis(25));
    }
    Ok(())
}

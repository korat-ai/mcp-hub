use serde_json::{Value, json};
use std::io::{self, BufRead, Write};

fn main() -> io::Result<()> {
    // A local marker lets the smoke test distinguish spawn, clean EOF, and no spawn.
    let mut args = std::env::args_os().skip(1);
    let marker = args.next().expect("synthetic marker required");
    let hang_on_close = args.next().is_some_and(|arg| arg == "--hang-on-close");
    assert!(std::env::var_os("KORAT_RUST_PUBLISHER_BEARER").is_none());
    std::fs::write(&marker, std::process::id().to_string())?;
    handle_mcp()?;
    if hang_on_close {
        loop {
            std::thread::park();
        }
    }
    std::fs::write(marker, "closed")?;
    Ok(())
}

fn handle_mcp() -> io::Result<()> {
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
    }
    Ok(())
}

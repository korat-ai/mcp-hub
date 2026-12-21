//! Standalone host/client built from the unpacked crate.
use std::{error::Error, net::Shutdown, os::fd::AsFd, os::unix::net::UnixStream, time::Duration};

use korat_publisher::{CancellationToken, PublishedTool, Publisher, PublisherError};
use rmcp::{
    ServiceExt,
    model::{
        CallToolRequestParams, CallToolResponse, ClientConfig, Implementation, ProtocolVersion,
    },
};
use serde::Deserialize;
use serde_json::json;

type Result<T> = std::result::Result<T, Box<dyn Error>>;

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Lookup {
    runbook_id: String,
}

async fn serve() -> Result<()> {
    let definition = serde_json::from_value(json!({
        "name": "get_runbook",
        "description": "Read the synthetic release rollback runbook.",
        "inputSchema": {
            "type": "object", "additionalProperties": false,
            "properties": {"runbook_id": {"type": "string"}}, "required": ["runbook_id"]
        },
        "annotations": {"readOnlyHint": true}
    }))?;
    let tool = PublishedTool::typed(definition, |lookup: Lookup, _| async move {
        if lookup.runbook_id != "release-rollback" {
            return Err(PublisherError::ToolFailed);
        }
        let title = "Synthetic release rollback runbook";
        let marker = "SYNTHETIC-RUNBOOK-RELEASE-ROLLBACK-v1";
        Ok(json!({
            "title": title, "marker": marker,
            "document": format!("# {title}\n\nFixture: {marker}\n\nThis is a synthetic document. Reading it performs no rollback.")
        }))
    })?;
    let publisher = Publisher::new("runbooks", vec![tool])?;
    publisher
        .serve(
            (tokio::io::stdin(), tokio::io::stdout()),
            CancellationToken::new(),
        )
        .await?;
    Ok(())
}

async fn consume() -> Result<()> {
    let config = ClientConfig::new(Default::default(), Implementation::new("example", "1"))
        .with_protocol_version(ProtocolVersion::LATEST_WITH_INITIALIZE);
    let mut client = config
        .serve((tokio::io::stdin(), tokio::io::stdout()))
        .await?;
    let info = client.peer_info().ok_or("no initialization")?;
    let server = info.server_info.as_ref().ok_or("missing server identity")?;
    let catalog = client.list_tools(None).await?;
    let call = |args| {
        client.call_tool_once(CallToolRequestParams::new("get_runbook").with_arguments(args))
    };
    let invalid_id = [("runbook_id".to_owned(), json!(null))]
        .into_iter()
        .collect();
    let CallToolResponse::Complete(invalid) = call(invalid_id).await? else {
        return Err("unexpected pending result for invalid input".into());
    };
    let unknown = [("runbook_id".to_owned(), json!("not-found"))]
        .into_iter()
        .collect();
    let CallToolResponse::Complete(missing) = call(unknown).await? else {
        return Err("unexpected pending result for a missing document".into());
    };
    let input = serde_json::from_slice(&std::fs::read("arguments.json")?)?;
    let CallToolResponse::Complete(reply) = call(input).await? else {
        return Err("unexpected pending result for the requested document".into());
    };
    std::fs::write(
        "observed.json",
        serde_json::to_vec(&json!({
            "version": server.version, "protocol": info.protocol_version,
            "catalog": catalog, "invalid": invalid, "missing": missing, "reply": reply
        }))?,
    )?;
    client.close().await?;
    Ok(())
}

#[tokio::main(flavor = "current_thread")]
async fn main() -> Result<()> {
    // The test runner connects both standard streams to one anonymous local pair.
    // Wake the blocking stdin reader before Tokio waits for it at shutdown.
    let stream = UnixStream::from(std::io::stdin().as_fd().try_clone_to_owned()?);
    let result = tokio::time::timeout(Duration::from_secs(15), async {
        if std::env::args().nth(1).as_deref() == Some("serve") {
            serve().await
        } else {
            consume().await
        }
    })
    .await;
    let _ = stream.shutdown(Shutdown::Both);
    result?
}

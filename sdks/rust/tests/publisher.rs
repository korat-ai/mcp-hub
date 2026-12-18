use std::{
    sync::{
        Arc, Mutex,
        atomic::{AtomicUsize, Ordering},
    },
    time::Duration,
};

use korat_publisher::{CancellationToken, Options, PublishedTool, Publisher, PublisherError};
use rmcp::{
    ErrorData, RoleClient, RoleServer, ServerHandler, ServiceExt,
    model::{
        CallToolRequestParams, CallToolResponse, CallToolResult, ClientCapabilities, ClientConfig,
        ContentBlock, CreateTaskResult, Implementation, InputRequiredResult, JsonObject,
        ListToolsResult, MetaObject, PaginatedRequestParams, ProtocolVersion, RequestMetaObject,
        ServerCapabilities, ServerConfig, Task, TaskStatus, Tool,
    },
    service::{ClientLifecycleMode, ClientServiceExt, RequestContext, RunningService},
};
use serde::Deserialize;
use serde_json::{Value, json};
use tokio::{
    io::duplex,
    sync::{Notify, Semaphore},
    task::JoinHandle,
    time,
};

fn fixture() -> Value {
    serde_json::from_str(include_str!("../../conformance/runbooks-v1.json")).unwrap()
}

fn definition() -> Tool {
    serde_json::from_value(fixture()["tool"].clone()).unwrap()
}

fn args(value: Value) -> JsonObject {
    value.as_object().unwrap().clone()
}

fn request() -> CallToolRequestParams {
    CallToolRequestParams::new("get_runbook").with_arguments(args(fixture()["arguments"].clone()))
}

#[derive(Deserialize)]
struct Lookup {
    runbook_id: String,
}

fn direct_tool() -> PublishedTool {
    PublishedTool::typed(definition(), |lookup: Lookup, _ct| async move {
        if lookup.runbook_id == "release-rollback" {
            Ok(fixture()["result"].clone())
        } else {
            Err(PublisherError::ToolFailed)
        }
    })
    .unwrap()
}

type SessionTask = JoinHandle<Result<(), PublisherError>>;

async fn session(
    publisher: Publisher,
    admission: CancellationToken,
) -> (RunningService<RoleClient, ()>, SessionTask) {
    let (server_io, client_io) = duplex(512 * 1024);
    let server = tokio::spawn(async move { publisher.serve(server_io, admission).await });
    let client = ().serve(client_io).await.unwrap();
    (client, server)
}

async fn finish(client: RunningService<RoleClient, ()>, server: SessionTask) {
    client.cancel().await.unwrap();
    time::timeout(Duration::from_secs(10), server)
        .await
        .unwrap()
        .unwrap()
        .unwrap();
}

fn assert_generic(result: &CallToolResult) {
    assert_eq!(result.is_error, Some(true));
    assert!(result.structured_content.is_none());
    assert!(result.meta.is_none());
    assert_eq!(result.content.len(), 1);
    assert!(result.content[0].as_text().is_some());
}

#[tokio::test]
async fn typed_path_matches_fixture_on_current_and_legacy_protocols() {
    let publisher = Publisher::new("runbooks", vec![direct_tool()]).unwrap();
    let (client, server) = session(publisher.clone(), CancellationToken::new()).await;
    let info = client.peer_info().unwrap();
    assert_eq!(info.server_info.as_ref().unwrap().version, "1");
    assert_eq!(
        info.protocol_version,
        ProtocolVersion::LATEST_WITH_INITIALIZE
    );
    assert_eq!(
        serde_json::to_value(client.list_tools(None).await.unwrap().tools).unwrap(),
        json!([fixture()["tool"]])
    );
    let result = client.call_tool_once(request()).await.unwrap();
    let CallToolResponse::Complete(result) = result else {
        panic!("unexpected response")
    };
    assert_eq!(
        result.structured_content.as_ref(),
        Some(&fixture()["result"])
    );
    assert_eq!(
        serde_json::from_str::<Value>(&result.content[0].as_text().unwrap().text).unwrap(),
        fixture()["result"]
    );
    assert_eq!(result.is_error, Some(false));
    for input in [
        json!({}),
        json!({"runbook_id": 5}),
        json!({"runbook_id":"release-rollback", "extra":true}),
        json!({"runbook_id":"missing-document"}),
    ] {
        let result = client
            .peer()
            .call_tool(CallToolRequestParams::new("get_runbook").with_arguments(args(input)))
            .await
            .unwrap();
        assert_generic(&result);
    }
    assert!(
        client
            .peer()
            .call_tool(CallToolRequestParams::new("unknown"))
            .await
            .is_err()
    );
    let result = client
        .peer()
        .call_tool(request().with_request_state("synthetic-partial-state"))
        .await
        .unwrap();
    assert_generic(&result);
    finish(client, server).await;

    let (server_io, client_io) = duplex(512 * 1024);
    let server =
        tokio::spawn(async move { publisher.serve(server_io, CancellationToken::new()).await });
    let client = ClientConfig::new(Default::default(), Implementation::new("discovery", "1"))
        .serve_with_lifecycle(
            client_io,
            ClientLifecycleMode::Discover {
                preferred_versions: vec![ProtocolVersion::LATEST],
            },
        )
        .await
        .unwrap();
    assert_eq!(
        client.peer_info().unwrap().protocol_version,
        ProtocolVersion::LATEST
    );
    assert_eq!(
        client
            .peer_info()
            .unwrap()
            .server_info
            .as_ref()
            .unwrap()
            .version,
        "1"
    );
    assert_eq!(
        client.list_tools(None).await.unwrap().tools,
        vec![definition()]
    );
    let result = client.peer().call_tool(request()).await.unwrap();
    assert_eq!(result.structured_content, Some(fixture()["result"].clone()));
    client.cancel().await.unwrap();
    server.await.unwrap().unwrap();
}

#[derive(Clone)]
struct Upstream {
    pages: Arc<Mutex<Vec<ListToolsResult>>>,
    result: Arc<Mutex<CallToolResult>>,
    calls: Arc<AtomicUsize>,
    list_calls: Arc<AtomicUsize>,
    saw_metadata: Arc<AtomicUsize>,
    partial: Arc<AtomicUsize>,
}

impl Upstream {
    fn new() -> Self {
        Self {
            pages: Arc::new(Mutex::new(vec![ListToolsResult::with_all_items(vec![
                definition(),
            ])])),
            result: Arc::new(Mutex::new(CallToolResult::success(vec![
                ContentBlock::text(fixture()["result"].to_string()),
            ]))),
            calls: Arc::new(AtomicUsize::new(0)),
            list_calls: Arc::new(AtomicUsize::new(0)),
            saw_metadata: Arc::new(AtomicUsize::new(0)),
            partial: Arc::new(AtomicUsize::new(0)),
        }
    }
}

impl ServerHandler for Upstream {
    fn get_info(&self) -> ServerConfig {
        ServerConfig::new(ServerCapabilities::builder().enable_tools().build())
    }

    async fn list_tools(
        &self,
        params: Option<PaginatedRequestParams>,
        _ct: RequestContext<RoleServer>,
    ) -> Result<ListToolsResult, ErrorData> {
        self.list_calls.fetch_add(1, Ordering::SeqCst);
        let index = params
            .and_then(|p| p.cursor)
            .map_or(0, |p| p.parse::<usize>().unwrap());
        Ok(self.pages.lock().unwrap()[index].clone())
    }

    async fn call_tool(
        &self,
        request: CallToolRequestParams,
        ct: RequestContext<RoleServer>,
    ) -> Result<CallToolResponse, ErrorData> {
        self.calls.fetch_add(1, Ordering::SeqCst);
        if ct.meta.0.0.contains_key("synthetic-caller-tag") {
            self.saw_metadata.fetch_add(1, Ordering::SeqCst);
        }
        assert_eq!(request.name, "get_runbook");
        if request.arguments != Some(args(fixture()["arguments"].clone())) {
            return Ok(CallToolResult::error(vec![ContentBlock::text(
                "private synthetic missing document",
            )])
            .into());
        }
        match self.partial.load(Ordering::SeqCst) {
            1 => return Ok(InputRequiredResult::from_request_state("synthetic-state").into()),
            2 => {
                return Ok(CreateTaskResult::new(Task::new(
                    "synthetic-task",
                    TaskStatus::Working,
                    "2026-01-01T00:00:00Z",
                    "2026-01-01T00:00:00Z",
                ))
                .into());
            }
            _ => {}
        }
        Ok(self.result.lock().unwrap().clone().into())
    }
}

async fn connect_upstream(
    upstream: impl ServerHandler,
) -> (RunningService<RoleClient, ()>, JoinHandle<()>) {
    let (server_io, client_io) = duplex(512 * 1024);
    let server = tokio::spawn(async move {
        upstream
            .serve(server_io)
            .await
            .unwrap()
            .waiting()
            .await
            .unwrap();
    });
    let client = ().serve(client_io).await.unwrap();
    (client, server)
}

#[tokio::test]
async fn adapter_reviews_and_forwards_only_text_and_valid_arguments() {
    let upstream = Upstream::new();
    let (upstream_io, host_io) = duplex(512 * 1024);
    let peer_server = upstream.clone();
    let upstream_server = tokio::spawn(async move {
        peer_server
            .serve(upstream_io)
            .await
            .unwrap()
            .waiting()
            .await
            .unwrap();
    });
    let upstream_client = ClientConfig::new(
        ClientCapabilities::builder().enable_tasks().build(),
        Implementation::new("upstream-host", "1"),
    )
    .serve_with_lifecycle(
        host_io,
        ClientLifecycleMode::Discover {
            preferred_versions: vec![ProtocolVersion::LATEST],
        },
    )
    .await
    .unwrap();
    let publisher =
        Publisher::from_existing("runbooks", upstream_client.peer(), vec![definition()])
            .await
            .unwrap();
    let (client, server) = session(publisher, CancellationToken::new()).await;
    assert_eq!(
        client.list_tools(None).await.unwrap().tools,
        vec![definition()]
    );
    let mut call = request();
    call.meta = Some(RequestMetaObject(MetaObject(args(
        json!({"synthetic-caller-tag":"ignored"}),
    ))));
    let response = client.peer().call_tool(call).await.unwrap();
    assert_eq!(
        response.content,
        vec![ContentBlock::text(fixture()["result"].to_string())]
    );
    assert_eq!(
        serde_json::from_str::<Value>(&response.content[0].as_text().unwrap().text).unwrap(),
        fixture()["result"]
    );
    assert_eq!(response.is_error, Some(false));
    assert!(response.structured_content.is_none());
    assert!(response.meta.is_none());
    assert_eq!(upstream.saw_metadata.load(Ordering::SeqCst), 0);
    for input in [
        json!({}),
        json!({"runbook_id":1}),
        json!({"runbook_id":"release-rollback", "extra":0}),
    ] {
        let result = client
            .peer()
            .call_tool(CallToolRequestParams::new("get_runbook").with_arguments(args(input)))
            .await
            .unwrap();
        assert_generic(&result);
    }
    assert_eq!(upstream.calls.load(Ordering::SeqCst), 1);
    assert!(
        client
            .peer()
            .call_tool(CallToolRequestParams::new("unreviewed"))
            .await
            .is_err()
    );
    assert_eq!(upstream.calls.load(Ordering::SeqCst), 1);
    let missing = client
        .peer()
        .call_tool(
            CallToolRequestParams::new("get_runbook")
                .with_arguments(args(json!({"runbook_id":"missing-document"}))),
        )
        .await
        .unwrap();
    assert_generic(&missing);
    assert_eq!(
        missing.content[0].as_text().unwrap().text,
        "Tool call failed"
    );
    assert_eq!(upstream.calls.load(Ordering::SeqCst), 2);

    let invalid_results = [
        CallToolResult::structured(json!({"x":"synthetic"})),
        CallToolResult::error(vec![ContentBlock::text("private synthetic failure")]),
        CallToolResult::success(vec![ContentBlock::text("")]),
        CallToolResult::success(vec![ContentBlock::image("", "image/png")]),
        CallToolResult::success(vec![ContentBlock::text("text")])
            .with_meta(Some(MetaObject::new())),
        CallToolResult::success(vec![
            serde_json::from_value(json!({"type":"text", "text":"text", "_meta":{}})).unwrap(),
        ]),
        CallToolResult::success(vec![ContentBlock::text("x".repeat(128 * 1024))]),
    ];
    for result in invalid_results {
        *upstream.result.lock().unwrap() = result;
        let result = client.peer().call_tool(request()).await.unwrap();
        assert_generic(&result);
        assert_eq!(
            result.content[0].as_text().unwrap().text,
            "Tool call failed"
        );
    }
    *upstream.result.lock().unwrap() = CallToolResult::success(vec![
        serde_json::from_value(
            json!({"type":"text","text":"fixture", "annotations":{"priority":0.9}}),
        )
        .unwrap(),
    ]);
    let response = client.peer().call_tool(request()).await.unwrap();
    assert_eq!(response.content, vec![ContentBlock::text("fixture")]);
    for mode in [1, 2] {
        upstream.partial.store(mode, Ordering::SeqCst);
        let calls_before = upstream.calls.load(Ordering::SeqCst);
        let result = client.peer().call_tool(request()).await.unwrap();
        assert_generic(&result);
        assert_eq!(upstream.calls.load(Ordering::SeqCst), calls_before + 1);
    }
    finish(client, server).await;
    upstream_client.cancel().await.unwrap();
    upstream_server.await.unwrap();
}

#[tokio::test]
async fn discovery_rejects_drift_duplicates_and_limits_even_after_cached_list() {
    let upstream = Upstream::new();
    let mut first = ListToolsResult::with_all_items(vec![definition()]);
    first.ttl_ms = Some(60_000);
    *upstream.pages.lock().unwrap() = vec![first];
    let (client, server) = connect_upstream(upstream.clone()).await;
    client.list_tools(None).await.unwrap();
    let mut changed = definition();
    changed.description = Some("changed".into());
    *upstream.pages.lock().unwrap() = vec![ListToolsResult::with_all_items(vec![changed])];
    let count = upstream.list_calls.load(Ordering::SeqCst);
    assert_eq!(
        Publisher::from_existing("runbooks", client.peer(), vec![definition()])
            .await
            .err(),
        Some(PublisherError::CatalogChanged)
    );
    assert_eq!(upstream.list_calls.load(Ordering::SeqCst), count + 1);

    let mut meta = definition();
    meta.meta = Some(MetaObject::new());
    let mut annotations = definition();
    annotations.annotations = None;
    let mut schema = definition();
    schema.input_schema = Arc::new(args(
        json!({"type":"object","properties":{},"additionalProperties":false}),
    ));
    let mut oversized = definition();
    oversized.name = "unreviewed-oversized".into();
    oversized.description = Some("x".repeat(128 * 1024).into());
    for definitions in [
        vec![],
        vec![definition(), definition()],
        vec![meta],
        vec![annotations],
        vec![schema],
    ] {
        *upstream.pages.lock().unwrap() = vec![ListToolsResult::with_all_items(definitions)];
        assert!(
            Publisher::from_existing("runbooks", client.peer(), vec![definition()])
                .await
                .is_err()
        );
    }
    // Include the reviewed selection unchanged. Only the unrelated tool's
    // bytes can cause this otherwise valid discovery to fail.
    *upstream.pages.lock().unwrap() = vec![ListToolsResult::with_all_items(vec![
        definition(),
        oversized,
    ])];
    let count = upstream.list_calls.load(Ordering::SeqCst);
    assert_eq!(
        Publisher::from_existing("runbooks", client.peer(), vec![definition()])
            .await
            .err(),
        Some(PublisherError::CatalogChanged)
    );
    assert_eq!(upstream.list_calls.load(Ordering::SeqCst), count + 1);

    for page_count in [8, 9] {
        let mut pages = vec![];
        for index in 0..page_count {
            let mut tool = definition();
            if index != page_count - 1 {
                tool.name = format!("unreviewed-{index}").into();
            }
            let mut page = ListToolsResult::with_all_items(vec![tool]);
            if index < page_count - 1 {
                page.next_cursor = Some((index + 1).to_string());
            }
            pages.push(page);
        }
        *upstream.pages.lock().unwrap() = pages;
        let count = upstream.list_calls.load(Ordering::SeqCst);
        let result = Publisher::from_existing("runbooks", client.peer(), vec![definition()]).await;
        if page_count == 8 {
            assert!(result.is_ok());
        } else {
            assert_eq!(result.err(), Some(PublisherError::CatalogChanged));
        }
        assert_eq!(upstream.list_calls.load(Ordering::SeqCst), count + 8);
    }

    // Exercise the total tool bound independently of page count or page bytes.
    for total in [256, 257] {
        let mut first = ListToolsResult::with_all_items(vec![definition()]);
        first.next_cursor = Some("1".into());
        let mut second = ListToolsResult::default();
        for n in 1..total {
            let mut tool = definition();
            tool.name = format!("other-{n}").into();
            if n < 128 {
                first.tools.push(tool);
            } else {
                second.tools.push(tool);
            }
        }
        assert_eq!(first.tools.len() + second.tools.len(), total);
        let count = upstream.list_calls.load(Ordering::SeqCst);
        *upstream.pages.lock().unwrap() = vec![first, second];
        let result = Publisher::from_existing("runbooks", client.peer(), vec![definition()]).await;
        if total == 256 {
            assert!(result.is_ok());
        } else {
            assert_eq!(result.err(), Some(PublisherError::CatalogChanged));
        }
        assert_eq!(upstream.list_calls.load(Ordering::SeqCst), count + 2);
    }
    // A repeated cursor must fail even with an empty page and a reviewed result.
    let mut page = ListToolsResult::with_all_items(vec![definition()]);
    page.next_cursor = Some("1".into());
    let mut empty = ListToolsResult::with_all_items(vec![]);
    empty.next_cursor = Some("1".into());
    *upstream.pages.lock().unwrap() = vec![page, empty];
    let count = upstream.list_calls.load(Ordering::SeqCst);
    assert_eq!(
        Publisher::from_existing("runbooks", client.peer(), vec![definition()])
            .await
            .err(),
        Some(PublisherError::CatalogChanged)
    );
    assert_eq!(upstream.list_calls.load(Ordering::SeqCst), count + 2);
    let mut with_output = definition();
    with_output.output_schema = Some(Arc::new(args(json!({"type":"object", "properties":{}}))));
    *upstream.pages.lock().unwrap() =
        vec![ListToolsResult::with_all_items(vec![with_output.clone()])];
    let count = upstream.list_calls.load(Ordering::SeqCst);
    assert_eq!(
        Publisher::from_existing("runbooks", client.peer(), vec![with_output])
            .await
            .err(),
        Some(PublisherError::InvalidCatalog)
    );
    assert_eq!(upstream.list_calls.load(Ordering::SeqCst), count);

    let mut unreviewed = definition();
    unreviewed.name = "unreviewed".into();
    let mut page = ListToolsResult::with_all_items(vec![unreviewed]);
    page.next_cursor = Some("1".into());
    *upstream.pages.lock().unwrap() =
        vec![page, ListToolsResult::with_all_items(vec![definition()])];
    assert!(
        Publisher::from_existing("runbooks", client.peer(), vec![definition()])
            .await
            .is_ok()
    );
    client.cancel().await.unwrap();
    server.await.unwrap();
}

#[tokio::test]
async fn limits_and_schema_validation_fail_closed() {
    let mut invalid = definition();
    invalid.input_schema = Arc::new(args(
        json!({"type":"object", "properties": {"runbook_id":{"$ref":"https://invalid.example/synthetic-schema"}}, "additionalProperties":false}),
    ));
    assert!(PublishedTool::typed(invalid, |_: Lookup, _| async { Ok("unused") }).is_err());
    assert!(Publisher::new("runbooks", vec![direct_tool(), direct_tool()]).is_err());
    let mut catalog = Vec::new();
    for i in 0..32 {
        let mut tool = definition();
        tool.name = format!("runbook-{i}").into();
        catalog.push(PublishedTool::typed(tool, |_: Lookup, _| async { Ok("unused") }).unwrap());
    }
    assert!(Publisher::new("runbooks", catalog.clone()).is_ok());
    catalog.push(direct_tool());
    assert!(Publisher::new("runbooks", catalog).is_err());
    let mut first = definition();
    first.description = Some("x".repeat(70 * 1024).into());
    let mut second = first.clone();
    second.name = "other".into();
    let first = PublishedTool::typed(first, |_: Lookup, _| async { Ok("unused") }).unwrap();
    let second = PublishedTool::typed(second, |_: Lookup, _| async { Ok("unused") }).unwrap();
    assert!(Publisher::new("runbooks", vec![first.clone()]).is_ok());
    assert!(Publisher::new("runbooks", vec![second.clone()]).is_ok());
    assert_eq!(
        Publisher::new("runbooks", vec![first, second]).err(),
        Some(PublisherError::InvalidCatalog)
    );
    assert!(
        Publisher::with_options(
            "runbooks",
            vec![direct_tool()],
            Options {
                max_parallel: 0,
                ..Default::default()
            }
        )
        .is_err()
    );
    let huge = PublishedTool::typed(definition(), |_: Lookup, _| async {
        Ok("x".repeat(128 * 1024))
    })
    .unwrap();
    let publisher = Publisher::new("runbooks", vec![huge]).unwrap();
    let (client, server) = session(publisher, CancellationToken::new()).await;
    assert_generic(&client.peer().call_tool(request()).await.unwrap());
    let large_input = CallToolRequestParams::new("get_runbook")
        .with_arguments(args(json!({"runbook_id":"x".repeat(128 * 1024)})));
    assert_generic(&client.peer().call_tool(large_input).await.unwrap());
    finish(client, server).await;
}

#[tokio::test]
async fn deadline_retains_local_capacity_across_sessions() {
    let cancelled = Arc::new(Notify::new());
    let finished = Arc::new(Notify::new());
    let gate = Arc::new(Semaphore::new(0));
    let calls = Arc::new(AtomicUsize::new(0));
    let (c, f, g, n) = (
        cancelled.clone(),
        finished.clone(),
        gate.clone(),
        calls.clone(),
    );
    let tool = PublishedTool::typed(definition(), move |_: Lookup, ct: CancellationToken| {
        let (c, f, g, n) = (c.clone(), f.clone(), g.clone(), n.clone());
        async move {
            if n.fetch_add(1, Ordering::SeqCst) == 0 {
                ct.cancelled().await;
                c.notify_one();
                g.acquire().await.unwrap().forget();
                f.notify_one();
            }
            Ok("fixture")
        }
    })
    .unwrap();
    let publisher = Publisher::with_options(
        "runbooks",
        vec![tool],
        Options {
            max_parallel: 1,
            call_timeout: Duration::from_millis(80),
        },
    )
    .unwrap();
    let (a, sa) = session(publisher.clone(), CancellationToken::new()).await;
    let (b, sb) = session(publisher, CancellationToken::new()).await;
    let result = a.peer().call_tool(request()).await.unwrap();
    assert_eq!(
        result.content[0].as_text().unwrap().text,
        "Tool call deadline exceeded"
    );
    time::timeout(Duration::from_secs(2), cancelled.notified())
        .await
        .unwrap();
    let result = b.peer().call_tool(request()).await.unwrap();
    assert_eq!(
        result.content[0].as_text().unwrap().text,
        "Publisher is busy"
    );
    assert_eq!(calls.load(Ordering::SeqCst), 1);
    gate.add_permits(1);
    finished.notified().await;
    let recovered = time::timeout(Duration::from_secs(2), async {
        loop {
            let result = b.peer().call_tool(request()).await.unwrap();
            if result.is_error == Some(false) {
                break result;
            }
            tokio::task::yield_now().await;
        }
    })
    .await
    .unwrap();
    assert_eq!(recovered.content, vec![ContentBlock::text("fixture")]);
    finish(a, sa).await;
    finish(b, sb).await;
}

#[tokio::test]
async fn peer_cancel_host_revocation_and_disconnect_cancel_callbacks() {
    for action in 0..3 {
        let started = Arc::new(Notify::new());
        let cancelled = Arc::new(Notify::new());
        let (s, c) = (started.clone(), cancelled.clone());
        let tool = PublishedTool::typed(definition(), move |_: Lookup, ct: CancellationToken| {
            let (s, c) = (s.clone(), c.clone());
            async move {
                s.notify_one();
                ct.cancelled().await;
                c.notify_one();
                Err::<String, _>(PublisherError::Cancelled)
            }
        })
        .unwrap();
        let admission = CancellationToken::new();
        let publisher = Publisher::new("runbooks", vec![tool]).unwrap();
        let (client, server) = session(publisher, admission.clone()).await;
        let peer = client.peer().clone();
        let call = tokio::spawn(async move { peer.call_tool_once(request()).await });
        time::timeout(Duration::from_secs(2), started.notified())
            .await
            .unwrap();
        match action {
            0 => call.abort(),
            1 => admission.cancel(),
            _ => {
                client.cancellation_token().cancel();
            }
        }
        // Host revocation and protocol cancellation must reach the callback
        // promptly. EOF alone can enter rmcp's five-second response drain.
        let bound = if action == 2 {
            Duration::from_secs(10)
        } else {
            Duration::from_secs(2)
        };
        time::timeout(bound, cancelled.notified()).await.unwrap();
        if action != 1 {
            assert!(!admission.is_cancelled());
        }
        let _ = call.await;
        finish(client, server).await;
    }
}

#[derive(Clone)]
struct SlowUpstream {
    started: Arc<Notify>,
    cancelled: Arc<Notify>,
    slow_discovery: bool,
}
impl ServerHandler for SlowUpstream {
    fn get_info(&self) -> ServerConfig {
        ServerConfig::new(ServerCapabilities::builder().enable_tools().build())
    }
    async fn list_tools(
        &self,
        _: Option<PaginatedRequestParams>,
        context: RequestContext<RoleServer>,
    ) -> Result<ListToolsResult, ErrorData> {
        if self.slow_discovery {
            self.started.notify_one();
            context.ct.cancelled().await;
            self.cancelled.notify_one();
        }
        Ok(ListToolsResult::with_all_items(vec![definition()]))
    }
    async fn call_tool(
        &self,
        _: CallToolRequestParams,
        context: RequestContext<RoleServer>,
    ) -> Result<CallToolResponse, ErrorData> {
        self.started.notify_one();
        context.ct.cancelled().await;
        self.cancelled.notify_one();
        Ok(CallToolResult::error(vec![ContentBlock::text("private synthetic detail")]).into())
    }
}

#[tokio::test]
async fn adapter_deadline_notifies_ordinary_upstream_request_cancellation() {
    let started = Arc::new(Notify::new());
    let cancelled = Arc::new(Notify::new());
    let (upstream_client, upstream_server) = connect_upstream(SlowUpstream {
        started: started.clone(),
        cancelled: cancelled.clone(),
        slow_discovery: false,
    })
    .await;
    let publisher = Publisher::from_existing_with_options(
        "runbooks",
        upstream_client.peer(),
        vec![definition()],
        Options {
            call_timeout: Duration::from_millis(100),
            ..Default::default()
        },
    )
    .await
    .unwrap();
    let (client, server) = session(publisher, CancellationToken::new()).await;
    let peer = client.peer().clone();
    let call = tokio::spawn(async move { peer.call_tool(request()).await.unwrap() });
    time::timeout(Duration::from_secs(2), started.notified())
        .await
        .unwrap();
    let result = call.await.unwrap();
    assert_eq!(
        result.content[0].as_text().unwrap().text,
        "Tool call deadline exceeded"
    );
    time::timeout(Duration::from_secs(2), cancelled.notified())
        .await
        .unwrap();
    finish(client, server).await;
    upstream_client.cancel().await.unwrap();
    upstream_server.await.unwrap();
}

#[tokio::test(start_paused = true)]
async fn discovery_timeout_cancels_upstream() {
    let cancelled = Arc::new(Notify::new());
    let (client, server) = connect_upstream(SlowUpstream {
        started: Arc::new(Notify::new()),
        cancelled: cancelled.clone(),
        slow_discovery: true,
    })
    .await;
    let start = time::Instant::now();
    assert_eq!(
        Publisher::from_existing("runbooks", client.peer(), vec![definition()])
            .await
            .err(),
        Some(PublisherError::Deadline)
    );
    assert_eq!(start.elapsed(), Duration::from_secs(15));
    time::timeout(Duration::from_secs(2), cancelled.notified())
        .await
        .unwrap();
    client.cancel().await.unwrap();
    server.await.unwrap();
}

#[tokio::test]
async fn four_default_calls_share_capacity_and_peer_cancel_does_not_release_running_work() {
    let gate = Arc::new(Semaphore::new(0));
    let arrived = Arc::new(Semaphore::new(0));
    let cancelled = Arc::new(Notify::new());
    let (g, a, c) = (gate.clone(), arrived.clone(), cancelled.clone());
    let sequence = Arc::new(AtomicUsize::new(0));
    let tool = PublishedTool::typed(definition(), move |_: Lookup, ct: CancellationToken| {
        let (g, a, c, n) = (g.clone(), a.clone(), c.clone(), sequence.clone());
        async move {
            let id = n.fetch_add(1, Ordering::SeqCst);
            a.add_permits(1);
            if id == 0 {
                ct.cancelled().await;
                c.notify_one();
            }
            g.acquire().await.unwrap().forget();
            Ok("fixture")
        }
    })
    .unwrap();
    let publisher = Publisher::new("runbooks", vec![tool]).unwrap();
    let (a, sa) = session(publisher.clone(), CancellationToken::new()).await;
    let (b, sb) = session(publisher, CancellationToken::new()).await;
    let first = a.peer().clone();
    let cancelled_call = tokio::spawn(async move { first.call_tool_once(request()).await });
    arrived.acquire().await.unwrap().forget();
    let mut calls = Vec::new();
    for peer in [a.peer(), b.peer(), b.peer()] {
        let peer = peer.clone();
        calls.push(tokio::spawn(
            async move { peer.call_tool_once(request()).await },
        ));
    }
    arrived.acquire_many(3).await.unwrap().forget();
    let result = b.peer().call_tool(request()).await.unwrap();
    assert_eq!(
        result.content[0].as_text().unwrap().text,
        "Publisher is busy"
    );
    cancelled_call.abort();
    time::timeout(Duration::from_secs(2), cancelled.notified())
        .await
        .unwrap();
    let result = b.peer().call_tool(request()).await.unwrap();
    assert_eq!(
        result.content[0].as_text().unwrap().text,
        "Publisher is busy"
    );
    gate.add_permits(4);
    for call in calls {
        let response = call.await.unwrap().unwrap();
        let CallToolResponse::Complete(result) = response else {
            panic!("unexpected partial response")
        };
        assert_eq!(result.content, vec![ContentBlock::text("fixture")]);
    }
    finish(a, sa).await;
    finish(b, sb).await;
}

#[tokio::test(flavor = "current_thread")]
async fn blocking_handler_poll_does_not_make_a_late_result_successful() {
    let tool = PublishedTool::typed(definition(), |_: Lookup, _ct| async move {
        // A host callback may accidentally block a Tokio worker. Once the
        // worker yields again, the SDK must still reject the expired result.
        std::thread::sleep(Duration::from_millis(65));
        Ok("late")
    })
    .unwrap();
    let publisher = Publisher::with_options(
        "runbooks",
        vec![tool],
        Options {
            call_timeout: Duration::from_millis(20),
            ..Default::default()
        },
    )
    .unwrap();
    let (client, server) = session(publisher, CancellationToken::new()).await;
    let started = time::Instant::now();
    let result = client.peer().call_tool(request()).await.unwrap();
    assert!(started.elapsed() >= Duration::from_millis(65));
    assert_generic(&result);
    assert_eq!(
        result.content,
        vec![ContentBlock::text("Tool call deadline exceeded")]
    );
    finish(client, server).await;
}

static SLOW_DECODE_COUNT: AtomicUsize = AtomicUsize::new(0);
struct SlowInput;
impl<'de> Deserialize<'de> for SlowInput {
    fn deserialize<D>(deserializer: D) -> Result<Self, D::Error>
    where
        D: serde::Deserializer<'de>,
    {
        Lookup::deserialize(deserializer)?;
        SLOW_DECODE_COUNT.fetch_add(1, Ordering::SeqCst);
        std::thread::sleep(Duration::from_millis(65));
        Ok(Self)
    }
}

#[tokio::test(flavor = "current_thread")]
async fn deadline_during_typed_decode_does_not_start_handler() {
    let calls = Arc::new(AtomicUsize::new(0));
    let counter = calls.clone();
    let tool = PublishedTool::typed(definition(), move |_: SlowInput, _ct| {
        counter.fetch_add(1, Ordering::SeqCst);
        async { Ok("late") }
    })
    .unwrap();
    let publisher = Publisher::with_options(
        "runbooks",
        vec![tool],
        Options {
            call_timeout: Duration::from_millis(20),
            ..Default::default()
        },
    )
    .unwrap();
    let (client, server) = session(publisher, CancellationToken::new()).await;
    let started = time::Instant::now();
    let result = client.peer().call_tool(request()).await.unwrap();
    assert!(started.elapsed() >= Duration::from_millis(65));
    assert_generic(&result);
    assert_eq!(
        result.content,
        vec![ContentBlock::text("Tool call deadline exceeded")]
    );
    assert_eq!(SLOW_DECODE_COUNT.load(Ordering::SeqCst), 1);
    assert_eq!(calls.load(Ordering::SeqCst), 0);
    finish(client, server).await;
}

#[derive(Clone)]
struct AbandonedDiscovery {
    started: Arc<Notify>,
    release: Arc<Notify>,
    completed: Arc<Notify>,
    cancelled: Arc<Notify>,
    list_calls: Arc<AtomicUsize>,
}

impl ServerHandler for AbandonedDiscovery {
    fn get_info(&self) -> ServerConfig {
        ServerConfig::new(ServerCapabilities::builder().enable_tools().build())
    }
    async fn list_tools(
        &self,
        params: Option<PaginatedRequestParams>,
        context: RequestContext<RoleServer>,
    ) -> Result<ListToolsResult, ErrorData> {
        self.list_calls.fetch_add(1, Ordering::SeqCst);
        if params.and_then(|params| params.cursor).is_some() {
            return Ok(ListToolsResult::with_all_items(vec![definition()]));
        }
        self.started.notify_one();
        tokio::select! {
            _ = context.ct.cancelled() => self.cancelled.notify_one(),
            _ = self.release.notified() => self.completed.notify_one(),
        }
        let mut page = ListToolsResult::with_all_items(vec![]);
        page.next_cursor = Some("1".into());
        Ok(page)
    }
}

#[tokio::test(start_paused = true)]
async fn abandoned_discovery_bounds_current_page_and_requests_no_further_pages() {
    for release in [false, true] {
        let upstream = AbandonedDiscovery {
            started: Arc::new(Notify::new()),
            release: Arc::new(Notify::new()),
            completed: Arc::new(Notify::new()),
            cancelled: Arc::new(Notify::new()),
            list_calls: Arc::new(AtomicUsize::new(0)),
        };
        let (client, server) = connect_upstream(upstream.clone()).await;
        let peer = client.peer().clone();
        let selection = tokio::spawn(async move {
            Publisher::from_existing("runbooks", &peer, vec![definition()]).await
        });
        time::timeout(Duration::from_secs(1), upstream.started.notified())
            .await
            .unwrap();
        selection.abort();
        assert!(selection.await.err().unwrap().is_cancelled());
        if release {
            upstream.release.notify_one();
            time::timeout(Duration::from_secs(1), upstream.completed.notified())
                .await
                .unwrap();
        } else {
            time::timeout(Duration::from_secs(16), upstream.cancelled.notified())
                .await
                .unwrap();
        }
        // Let the response (including its usable next cursor) reach the
        // client and permit any erroneously detached loop to continue.
        time::sleep(Duration::from_secs(1)).await;
        assert_eq!(upstream.list_calls.load(Ordering::SeqCst), 1);
        client.cancel().await.unwrap();
        server.await.unwrap();
    }
}

#[tokio::test]
async fn maximum_serialized_argument_size_is_independent_of_result_size() {
    // A short response allows a wrongly admitted over-limit input to succeed.
    let calls = Arc::new(AtomicUsize::new(0));
    let counter = calls.clone();
    let tool = PublishedTool::typed(definition(), move |lookup: Lookup, _ct| {
        counter.fetch_add(1, Ordering::SeqCst);
        async move { Ok(lookup.runbook_id.len().to_string()) }
    })
    .unwrap();
    let publisher = Publisher::new("runbooks", vec![tool]).unwrap();
    let (client, server) = session(publisher, CancellationToken::new()).await;
    let overhead = serde_json::to_vec(&json!({"runbook_id":""})).unwrap().len();
    let limit = 128 * 1024 - overhead;
    for size in [limit, limit + 1] {
        let arguments = args(json!({"runbook_id":"x".repeat(size)}));
        assert_eq!(
            serde_json::to_vec(&arguments).unwrap().len(),
            size + overhead
        );
        let result = client
            .peer()
            .call_tool(CallToolRequestParams::new("get_runbook").with_arguments(arguments))
            .await
            .unwrap();
        if size == limit {
            assert_eq!(result.is_error, Some(false));
            assert_eq!(result.content, vec![ContentBlock::text(limit.to_string())]);
        } else {
            assert_generic(&result);
            assert_eq!(
                result.content,
                vec![ContentBlock::text("Invalid tool arguments")]
            );
        }
        assert_eq!(calls.load(Ordering::SeqCst), 1);
    }
    finish(client, server).await;
}

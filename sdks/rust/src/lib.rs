//! Portable MCP publisher for host-admitted sessions.
//!
//! The host owns authentication, transport admission, and upstream identity.
//! A publisher shares a fixed reviewed catalog and execution capacity across
//! its admitted sessions.

use std::{
    collections::{HashMap, HashSet},
    error::Error,
    fmt,
    future::Future,
    io::{self, Write},
    pin::Pin,
    sync::Arc,
    time::Duration,
};

use rmcp::{
    ErrorData, RoleClient, RoleServer, ServerHandler, ServiceExt,
    model::{
        CallToolRequestParams, CallToolResponse, CallToolResult, ClientRequest, ContentBlock,
        Implementation, JsonObject, ListToolsRequest, ListToolsResult, PaginatedRequestParams,
        ServerCapabilities, ServerConfig, ServerResult, Tool,
    },
    service::{Peer, PeerRequestOptions, QuitReason, RequestContext},
    transport::IntoTransport,
};
use serde::{Serialize, de::DeserializeOwned};
use serde_json::Value;
use tokio::{sync::Semaphore, time};
pub use tokio_util::sync::CancellationToken;

pub const CONTRACT_VERSION: &str = "1";
const MAX_TOOLS: usize = 32;
const MAX_BYTES: usize = 128 * 1024;
const MAX_DISCOVERY_PAGES: usize = 8;
const MAX_DISCOVERY_TOOLS: usize = 256;
const DISCOVERY_TIMEOUT: Duration = Duration::from_secs(15);

/// Public errors deliberately exclude application and peer details.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum PublisherError {
    InvalidCatalog,
    CatalogChanged,
    InvalidOptions,
    InvalidArguments,
    Unavailable,
    Busy,
    Cancelled,
    Deadline,
    ToolFailed,
}

impl fmt::Display for PublisherError {
    fn fmt(&self, formatter: &mut fmt::Formatter<'_>) -> fmt::Result {
        let message = match self {
            Self::InvalidCatalog => "Invalid tool catalog",
            Self::CatalogChanged => "Reviewed tool catalog does not match",
            Self::InvalidOptions => "Invalid publisher options",
            Self::InvalidArguments => "Invalid tool arguments",
            Self::Unavailable => "Publisher session unavailable",
            Self::Busy => "Publisher is busy",
            Self::Cancelled => "Tool call cancelled",
            Self::Deadline => "Tool call deadline exceeded",
            Self::ToolFailed => "Tool call failed",
        };
        formatter.write_str(message)
    }
}
impl Error for PublisherError {}

type Result<T> = std::result::Result<T, PublisherError>;
type CallFuture = Pin<Box<dyn Future<Output = Result<CallToolResult>> + Send>>;
type Handler = Arc<dyn Fn(JsonObject, CallBudget) -> CallFuture + Send + Sync>;

struct CallBudget {
    ct: CancellationToken,
    admission: CancellationToken,
    expires: time::Instant,
}

impl CallBudget {
    fn check(&self) -> Result<()> {
        if self.ct.is_cancelled() || self.admission.is_cancelled() {
            return Err(PublisherError::Cancelled);
        }
        if time::Instant::now() >= self.expires {
            return Err(PublisherError::Deadline);
        }
        Ok(())
    }
}

/// Per-publisher execution limits. Each publisher enforces its own limits.
#[derive(Clone, Copy, Debug)]
pub struct Options {
    pub max_parallel: usize,
    pub call_timeout: Duration,
}

impl Default for Options {
    fn default() -> Self {
        Self {
            max_parallel: 4,
            call_timeout: Duration::from_secs(30),
        }
    }
}

impl Options {
    fn validate(self) -> Result<Self> {
        if !(1..=32).contains(&self.max_parallel)
            || self.call_timeout.is_zero()
            || self.call_timeout > Duration::from_secs(300)
        {
            return Err(PublisherError::InvalidOptions);
        }
        Ok(self)
    }
}

/// A fixed definition and a local handler. The fields cannot be changed after
/// validation; all schema data is owned or shared immutably.
#[derive(Clone)]
pub struct PublishedTool {
    definition: Tool,
    input: Arc<jsonschema::Validator>,
    handler: Handler,
}

impl PublishedTool {
    /// Validate the declared schema and deserialize each call into `I` before
    /// invoking the application handler. Serialize `O` as a string or object.
    pub fn typed<I, O, F, Fut>(definition: Tool, handler: F) -> Result<Self>
    where
        I: DeserializeOwned + Send + 'static,
        O: Serialize + Send + 'static,
        F: Fn(I, CancellationToken) -> Fut + Send + Sync + 'static,
        Fut: Future<Output = Result<O>> + Send + 'static,
    {
        let input = compile_tool(&definition)?;
        let output = definition
            .output_schema
            .as_ref()
            .map(|schema| compile_schema(schema, false).map(Arc::new))
            .transpose()?;
        let handler = Arc::new(handler);
        Ok(Self {
            definition,
            input,
            handler: Arc::new(move |arguments, budget| {
                let handler = Arc::clone(&handler);
                let output = output.clone();
                Box::pin(async move {
                    let typed = serde_json::from_value(Value::Object(arguments))
                        .map_err(|_| PublisherError::InvalidArguments)?;
                    // Custom Deserialize implementations can block a Tokio
                    // worker. Recheck before entering any application work.
                    budget.check()?;
                    let result = handler(typed, budget.ct.clone())
                        .await
                        .map_err(|_| PublisherError::ToolFailed)?;
                    budget.check()?;
                    let value =
                        serde_json::to_value(result).map_err(|_| PublisherError::ToolFailed)?;
                    match value {
                        Value::String(text) if output.is_none() => {
                            Ok(CallToolResult::success(vec![ContentBlock::text(text)]))
                        }
                        Value::Object(_) if output.as_ref().is_none_or(|v| v.is_valid(&value)) => {
                            if !within_limit(&value) {
                                return Err(PublisherError::ToolFailed);
                            }
                            Ok(CallToolResult::structured(value))
                        }
                        _ => Err(PublisherError::ToolFailed),
                    }
                })
            }),
        })
    }

    fn existing(definition: Tool, upstream: Peer<RoleClient>) -> Result<Self> {
        let input = compile_tool(&definition)?;
        let name = definition.name.clone();
        Ok(Self {
            definition,
            input,
            handler: Arc::new(move |arguments, budget| {
                let upstream = upstream.clone();
                let name = name.clone();
                Box::pin(async move {
                    let request = CallToolRequestParams::new(name).with_arguments(arguments);
                    budget.check()?;
                    // call_tool_once does not follow MRTR requests or poll tasks.
                    // Its wait sends standard cancellation on drop.
                    let response = tokio::select! {
                        biased;
                        _ = budget.ct.cancelled() => return Err(PublisherError::Cancelled),
                        _ = budget.admission.cancelled() => return Err(PublisherError::Cancelled),
                        _ = time::sleep_until(budget.expires) => return Err(PublisherError::Deadline),
                        response = upstream.call_tool_once(request) => response,
                    }
                    .map_err(|_| PublisherError::ToolFailed)?;
                    budget.check()?;
                    let CallToolResponse::Complete(result) = response else {
                        return Err(PublisherError::ToolFailed);
                    };
                    copy_text(result)
                })
            }),
        })
    }
}

/// A portable library endpoint with fixed catalog and shared capacity.
/// Clone it to serve several independently admitted transports.
#[derive(Clone)]
pub struct Publisher {
    inner: Arc<PublisherInner>,
}

struct PublisherInner {
    name: String,
    tools: Vec<PublishedTool>,
    permits: Arc<Semaphore>,
    timeout: Duration,
}

impl Publisher {
    pub fn new(name: impl Into<String>, tools: Vec<PublishedTool>) -> Result<Self> {
        Self::with_options(name, tools, Options::default())
    }

    pub fn with_options(
        name: impl Into<String>,
        tools: Vec<PublishedTool>,
        options: Options,
    ) -> Result<Self> {
        let options = options.validate()?;
        let name = name.into();
        if name.trim().is_empty() || name.len() > 256 {
            return Err(PublisherError::InvalidCatalog);
        }
        validate_catalog(tools.iter().map(|tool| &tool.definition))?;
        Ok(Self {
            inner: Arc::new(PublisherInner {
                name,
                tools,
                permits: Arc::new(Semaphore::new(options.max_parallel)),
                timeout: options.call_timeout,
            }),
        })
    }

    /// Build from a host-owned, initialized peer and exact reviewed tool
    /// definitions. This does not connect to or own the upstream transport.
    pub async fn from_existing(
        name: impl Into<String>,
        upstream: &Peer<RoleClient>,
        reviewed: Vec<Tool>,
    ) -> Result<Self> {
        Self::from_existing_with_options(name, upstream, reviewed, Options::default()).await
    }

    pub async fn from_existing_with_options(
        name: impl Into<String>,
        upstream: &Peer<RoleClient>,
        reviewed: Vec<Tool>,
        options: Options,
    ) -> Result<Self> {
        options.validate()?;
        validate_catalog(reviewed.iter())?;
        if upstream.peer_info().is_none() {
            return Err(PublisherError::Unavailable);
        }
        let mut tools = Vec::with_capacity(reviewed.len());
        for definition in reviewed {
            if definition.output_schema.is_some() {
                return Err(PublisherError::InvalidCatalog);
            }
            tools.push(PublishedTool::existing(definition, upstream.clone())?);
        }
        verify_discovery(upstream, &tools).await?;
        Self::with_options(name, tools, options)
    }

    /// Serve one admitted official MCP transport until disconnect or the host
    /// cancels admission. The host supplies a fresh transport per session.
    pub async fn serve<T, E, A>(&self, transport: T, admission: CancellationToken) -> Result<()>
    where
        T: IntoTransport<RoleServer, E, A>,
        E: Error + Send + Sync + 'static,
    {
        // A session ending must not revoke its host or the other sessions.
        let session = admission.child_token();
        let _guard = session.clone().drop_guard();
        let running = Session {
            publisher: self.clone(),
            admission: session.clone(),
        }
        .serve_with_ct(transport, session)
        .await
        .map_err(|_| PublisherError::Unavailable)?;
        match running.waiting().await {
            Ok(QuitReason::Closed | QuitReason::Cancelled) => Ok(()),
            _ => Err(PublisherError::Unavailable),
        }
    }
}

struct Session {
    publisher: Publisher,
    admission: CancellationToken,
}

impl ServerHandler for Session {
    fn get_info(&self) -> ServerConfig {
        ServerConfig::new(ServerCapabilities::builder().enable_tools().build()).with_server_info(
            Implementation::new(&self.publisher.inner.name, CONTRACT_VERSION),
        )
    }

    async fn list_tools(
        &self,
        request: Option<PaginatedRequestParams>,
        _context: RequestContext<RoleServer>,
    ) -> std::result::Result<ListToolsResult, ErrorData> {
        if request.is_some_and(|params| params.cursor.is_some()) {
            return Err(ErrorData::invalid_params("Invalid tool list cursor", None));
        }
        Ok(ListToolsResult::with_all_items(
            self.publisher
                .inner
                .tools
                .iter()
                .map(|tool| tool.definition.clone())
                .collect(),
        ))
    }

    async fn call_tool(
        &self,
        request: CallToolRequestParams,
        context: RequestContext<RoleServer>,
    ) -> std::result::Result<CallToolResponse, ErrorData> {
        let inner = &self.publisher.inner;
        let expires = time::Instant::now() + inner.timeout;
        let Some(tool) = inner
            .tools
            .iter()
            .find(|tool| tool.definition.name == request.name)
        else {
            return Err(ErrorData::invalid_params("Unknown tool", None));
        };
        if request.input_responses.is_some() || request.request_state.is_some() {
            return Ok(error_result(PublisherError::InvalidArguments));
        }
        if context.ct.is_cancelled() || self.admission.is_cancelled() {
            return Ok(error_result(PublisherError::Cancelled));
        }
        let arguments = request.arguments.unwrap_or_default();
        if !within_limit(&arguments) {
            return Ok(error_result(PublisherError::InvalidArguments));
        }
        let Ok(permit) = Arc::clone(&inner.permits).try_acquire_owned() else {
            return Ok(error_result(PublisherError::Busy));
        };
        let ct = context.ct.child_token();
        let _guard = ct.clone().drop_guard();
        let budget = CallBudget {
            ct: ct.clone(),
            admission: self.admission.clone(),
            expires,
        };
        let tool = tool.clone();
        // Detach local work on cancellation rather than dropping its future:
        // the task (and its permit) survives until the handler actually exits.
        let worker = tokio::spawn(async move {
            let _permit = permit;
            budget.check()?;
            if !valid_arguments(&tool, &arguments) {
                return Err(PublisherError::InvalidArguments);
            }
            budget.check()?;
            let result = (tool.handler)(arguments, budget).await?;
            if !within_limit(&result) {
                return Err(PublisherError::ToolFailed);
            }
            Ok(result)
        });
        let result = tokio::select! {
            biased;
            _ = ct.cancelled() => Err(PublisherError::Cancelled),
            _ = self.admission.cancelled() => Err(PublisherError::Cancelled),
            _ = time::sleep_until(expires) => Err(PublisherError::Deadline),
            result = worker => result.unwrap_or(Err(PublisherError::ToolFailed)),
        };
        // A blocked Tokio worker can delay polling the timer. Never accept a
        // result after the absolute deadline (or after observed cancellation).
        if ct.is_cancelled() || self.admission.is_cancelled() {
            return Ok(error_result(PublisherError::Cancelled));
        }
        if time::Instant::now() >= expires {
            return Ok(error_result(PublisherError::Deadline));
        }
        Ok(match result {
            Ok(result) => result.into(),
            Err(error) => error_result(error),
        })
    }
}

fn error_result(error: PublisherError) -> CallToolResponse {
    CallToolResult::error(vec![ContentBlock::text(error.to_string())]).into()
}

fn within_limit(value: &impl Serialize) -> bool {
    struct LimitWriter(usize);
    impl Write for LimitWriter {
        fn write(&mut self, bytes: &[u8]) -> io::Result<usize> {
            self.0 = self.0.saturating_add(bytes.len());
            if self.0 > MAX_BYTES {
                return Err(io::Error::other("size limit exceeded"));
            }
            Ok(bytes.len())
        }
        fn flush(&mut self) -> io::Result<()> {
            Ok(())
        }
    }
    serde_json::to_writer(LimitWriter(0), value).is_ok()
}

fn validate_catalog<'a>(definitions: impl Iterator<Item = &'a Tool>) -> Result<()> {
    let tools: Vec<_> = definitions.cloned().collect();
    if tools.is_empty() || tools.len() > MAX_TOOLS {
        return Err(PublisherError::InvalidCatalog);
    }
    let mut names = HashSet::new();
    if tools.iter().any(|tool| !names.insert(&tool.name))
        || !within_limit(&ListToolsResult::with_all_items(tools))
    {
        return Err(PublisherError::InvalidCatalog);
    }
    Ok(())
}

fn compile_tool(definition: &Tool) -> Result<Arc<jsonschema::Validator>> {
    if definition.name.is_empty()
        || definition.name.len() > 128
        || !definition
            .name
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || b"_.-".contains(&b))
        || definition.meta.is_some()
        || definition.icons.is_some()
        || !within_limit(definition)
    {
        return Err(PublisherError::InvalidCatalog);
    }
    compile_schema(&definition.input_schema, true).map(Arc::new)
}

fn compile_schema(schema: &JsonObject, closed: bool) -> Result<jsonschema::Validator> {
    let properties = schema
        .get("properties")
        .and_then(Value::as_object)
        .ok_or(PublisherError::InvalidCatalog)?;
    if schema.get("type").and_then(Value::as_str) != Some("object")
        || properties.values().any(|property| !property.is_object())
        || (closed && schema.get("additionalProperties") != Some(&Value::Bool(false)))
        || schema.get("required").is_some_and(|required| {
            required.as_array().is_none_or(|required| {
                required.iter().any(|name| {
                    name.as_str()
                        .is_none_or(|name| !properties.contains_key(name))
                })
            })
        })
    {
        return Err(PublisherError::InvalidCatalog);
    }
    jsonschema::draft202012::options()
        .offline()
        .build(&Value::Object(schema.clone()))
        .map_err(|_| PublisherError::InvalidCatalog)
}

fn valid_arguments(tool: &PublishedTool, arguments: &JsonObject) -> bool {
    // Explicitly reject undeclared top-level keys, even if the reviewed schema
    // uses patternProperties or a composition that would otherwise allow one.
    let properties = &tool.definition.input_schema["properties"];
    arguments.keys().all(|key| properties.get(key).is_some())
        && tool.input.is_valid(&Value::Object(arguments.clone()))
}

async fn verify_discovery(upstream: &Peer<RoleClient>, tools: &[PublishedTool]) -> Result<()> {
    let expected: HashMap<_, _> = tools
        .iter()
        .map(|tool| (tool.definition.name.as_ref(), &tool.definition))
        .collect();
    let expiry = time::Instant::now() + DISCOVERY_TIMEOUT;
    let mut seen_names = HashSet::new();
    let mut seen_cursors = HashSet::new();
    let mut cursor = None;
    for _ in 0..MAX_DISCOVERY_PAGES {
        if time::Instant::now() >= expiry {
            return Err(PublisherError::Deadline);
        }
        // Bypass the SDK's response cache, including stale-on-error responses.
        let request = ClientRequest::ListToolsRequest(ListToolsRequest::with_param(
            PaginatedRequestParams::default().with_cursor(cursor),
        ));
        // Keep only the current official request's bounded wait alive if the
        // host abandons selection. Dropping RequestHandle::await_response
        // would also drop its standard timeout/cancellation mechanism. The
        // discovery loop stays in this future, so abandonment cannot fetch
        // subsequent pages.
        let upstream = upstream.clone();
        let page = tokio::spawn(async move {
            let remaining = expiry.saturating_duration_since(time::Instant::now());
            if remaining.is_zero() {
                return Err(PublisherError::Deadline);
            }
            let mut handle = time::timeout_at(
                expiry,
                upstream
                    .send_cancellable_request(request, PeerRequestOptions::with_timeout(remaining)),
            )
            .await
            .map_err(|_| PublisherError::Deadline)?
            .map_err(|_| PublisherError::Unavailable)?;
            // The official request handle cancels its request when its timeout
            // expires. Deduct send time to preserve the overall deadline.
            handle.options.timeout = Some(expiry.saturating_duration_since(time::Instant::now()));
            handle.await_response().await.map_err(|error| match error {
                rmcp::service::ServiceError::Timeout { .. } => PublisherError::Deadline,
                _ => PublisherError::Unavailable,
            })
        })
        .await
        .map_err(|_| PublisherError::Unavailable)??;
        if time::Instant::now() >= expiry {
            return Err(PublisherError::Deadline);
        }
        let ServerResult::ListToolsResult(page) = page else {
            return Err(PublisherError::CatalogChanged);
        };
        if !within_limit(&page)
            || page
                .result_type
                .as_ref()
                .is_some_and(|kind| !kind.is_complete())
            || seen_names.len() + page.tools.len() > MAX_DISCOVERY_TOOLS
        {
            return Err(PublisherError::CatalogChanged);
        }
        for actual in page.tools {
            if !seen_names.insert(actual.name.to_string())
                || expected
                    .get(actual.name.as_ref())
                    .is_some_and(|reviewed| **reviewed != actual)
            {
                return Err(PublisherError::CatalogChanged);
            }
        }
        if time::Instant::now() >= expiry {
            return Err(PublisherError::Deadline);
        }
        if let Some(next) = page.next_cursor {
            if next.is_empty() || !seen_cursors.insert(next.clone()) {
                return Err(PublisherError::CatalogChanged);
            }
            cursor = Some(next);
        } else {
            return if expected.keys().all(|name| seen_names.contains(*name)) {
                Ok(())
            } else {
                Err(PublisherError::CatalogChanged)
            };
        }
    }
    Err(PublisherError::CatalogChanged)
}

fn copy_text(result: CallToolResult) -> Result<CallToolResult> {
    if result
        .result_type
        .as_ref()
        .is_some_and(|kind| !kind.is_complete())
        || result.is_error == Some(true)
        || result.meta.is_some()
        || result.structured_content.is_some()
        || !within_limit(&result)
    {
        return Err(PublisherError::ToolFailed);
    }
    let mut content = Vec::with_capacity(result.content.len());
    let mut nonempty = false;
    for block in result.content {
        let ContentBlock::Text(text) = block else {
            return Err(PublisherError::ToolFailed);
        };
        if text.meta.is_some() {
            return Err(PublisherError::ToolFailed);
        }
        nonempty |= !text.text.is_empty();
        content.push(ContentBlock::text(text.text));
    }
    if !nonempty {
        return Err(PublisherError::ToolFailed);
    }
    Ok(CallToolResult::success(content))
}

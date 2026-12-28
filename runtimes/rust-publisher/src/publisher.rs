use crate::{
    Error, Result,
    config::Config,
    crypto::{PendingKey, SessionKey},
    stdio::{Stdio, StdioEvent},
    wire::{
        CloseSession, E2eKeyConfirm, E2eKeyOffer, FrameMetadata, GatewayToNodeMessage, Heartbeat,
        NodeHello, NodeToGatewayMessage, RelayFrame, ServerDesc, SyncMcpServers,
        gateway_to_node_message::Payload as Down,
        node_gateway_service_client::NodeGatewayServiceClient,
        node_to_gateway_message::Payload as Up,
    },
};
use std::{
    future::Future,
    time::{Duration, SystemTime, UNIX_EPOCH},
};
use tokio::{
    sync::mpsc,
    time::{Instant, MissedTickBehavior, interval, timeout},
};
use tokio_stream::wrappers::ReceiverStream;
use tonic::{
    Request, Streaming,
    metadata::MetadataValue,
    transport::{Certificate, ClientTlsConfig, Endpoint},
};
use zeroize::Zeroizing;

const IO_TIMEOUT: Duration = Duration::from_secs(10);
const HANDSHAKE_TIMEOUT: Duration = Duration::from_secs(10);
const HEARTBEAT_INTERVAL: Duration = Duration::from_secs(30);
const HEARTBEAT_DEADLINE: Duration = Duration::from_secs(70);
const MAX_WIRE_PAYLOAD: usize = 1024 * 1024;
// The gateway applies its 16 MiB policy to RelayFrame.ciphertext. Allow that
// frame plus protobuf headers to reach the publisher's session-level check.
const MAX_GATEWAY_MESSAGE: usize = 16 * 1024 * 1024 + 4096;
const MAX_SESSION_BYTES: usize = 250 * 1024 * 1024;
const STDOUT_CHUNK: usize = 4096;
const TO_PUBLISHER: &str = "client_to_server";
const TO_AGENT: &str = "server_to_client";

pub async fn publish(
    config: Config,
    bearer: Zeroizing<String>,
    shutdown: impl Future<Output = ()>,
) -> Result<()> {
    tokio::pin!(shutdown);
    let (relay, server_id) = tokio::select! {
        result = Relay::open(&config, bearer) => result?,
        _ = &mut shutdown => return Ok(()),
    };
    Publisher {
        relay,
        server_id,
        config,
        slot: None,
    }
    .run(shutdown)
    .await
}

struct Relay {
    send: mpsc::Sender<NodeToGatewayMessage>,
    recv: Streaming<GatewayToNodeMessage>,
}

impl Relay {
    async fn open(config: &Config, bearer: Zeroizing<String>) -> Result<(Self, String)> {
        let endpoint = Endpoint::from_shared(config.gateway.clone())
            .map_err(|_| Error("invalid publisher gateway URI"))?;
        let uri = endpoint.uri();
        if uri.scheme_str() != Some("https")
            || uri.authority().is_none_or(|a| a.as_str().contains('@'))
            || uri.query().is_some()
            || !matches!(uri.path(), "" | "/")
        {
            return Err(Error("publisher gateway must be an HTTPS origin"));
        }
        let tls = if let Some(path) = &config.ca_certificate {
            let pem =
                std::fs::read(path).map_err(|_| Error("cannot read configured CA certificate"))?;
            ClientTlsConfig::new().ca_certificate(Certificate::from_pem(pem))
        } else {
            ClientTlsConfig::new().with_webpki_roots()
        };
        let endpoint = endpoint
            .tls_config(tls)
            .map_err(|_| Error("invalid publisher TLS config"))?;
        let channel = timeout(IO_TIMEOUT, endpoint.connect())
            .await
            .map_err(|_| Error("gateway TLS connection timed out"))?
            .map_err(|_| Error("gateway TLS connection failed"))?;
        let mut client =
            NodeGatewayServiceClient::new(channel).max_decoding_message_size(MAX_GATEWAY_MESSAGE);

        let (send, requests) = mpsc::channel(8);
        let mut request = Request::new(ReceiverStream::new(requests));
        let header = Zeroizing::new(format!("Bearer {}", bearer.as_str()));
        if bearer.is_empty() || bearer.bytes().any(|b| b.is_ascii_whitespace()) {
            return Err(Error("invalid local Bearer credential"));
        }
        let mut auth = MetadataValue::try_from(header.as_str())
            .map_err(|_| Error("invalid local Bearer credential"))?;
        auth.set_sensitive(true);
        request.metadata_mut().insert("authorization", auth);
        send.send(node_message(Up::Hello(NodeHello {
            space_id: config.space_id.clone(),
            node_id: config.node_id.clone(),
            display_name: "Rust MCP Publisher".into(),
            node_kind: "publisher".into(),
            capabilities: vec!["e2e-v1".into()],
            os: std::env::consts::OS.into(),
            arch: std::env::consts::ARCH.into(),
            ..Default::default()
        })))
        .await
        .map_err(|_| Error("cannot send publisher hello"))?;

        let recv = timeout(IO_TIMEOUT, client.connect(request))
            .await
            .map_err(|_| Error("gateway call timed out"))?
            .map_err(|_| Error("gateway call denied or unavailable"))?
            .into_inner();
        let mut relay = Self { send, recv };
        let Down::Hello(hello) = relay.startup_message().await? else {
            return Err(Error("gateway refused publisher hello"));
        };
        if hello.gateway_id.is_empty() || hello.resolved_space_id != config.space_id {
            return Err(Error("gateway resolved an unexpected Space"));
        }
        relay
            .send(Up::SyncMcpServers(SyncMcpServers {
                node_id: config.node_id.clone(),
                servers: vec![ServerDesc {
                    display_name: config.registration_name.clone(),
                    transport: "stdio".into(),
                    command: config.registration_command.clone(),
                    args: Vec::new(),
                    // The hub offers the server only to apps that can encrypt. The refusals in
                    // `Publisher` do not depend on it.
                    encrypted_only: true,
                }],
            }))
            .await?;
        let Down::PublishMcpServerAck(ack) = relay.startup_message().await? else {
            return Err(Error("gateway refused the configured publication"));
        };
        if !valid_id(&ack.mcp_server_id)
            || !ack.request_id.is_empty()
            || ack.display_name != config.registration_name
        {
            return Err(Error("gateway acknowledged a different publication"));
        }
        Ok((relay, ack.mcp_server_id))
    }

    async fn receive(&mut self) -> Result<GatewayToNodeMessage> {
        self.recv
            .message()
            .await
            .map_err(|_| Error("gateway stream failed"))?
            .ok_or(Error("gateway disconnected"))
    }

    async fn startup_message(&mut self) -> Result<Down> {
        timeout(IO_TIMEOUT, self.recv.message())
            .await
            .map_err(|_| Error("gateway handshake timed out"))?
            .map_err(|_| Error("gateway handshake rejected"))?
            .and_then(|message| message.payload)
            .ok_or(Error("gateway sent no handshake response"))
    }

    async fn send(&self, payload: Up) -> Result<()> {
        timeout(IO_TIMEOUT, self.send.send(node_message(payload)))
            .await
            .map_err(|_| Error("gateway send timed out"))?
            .map_err(|_| Error("gateway stream closed"))
    }
}

struct Publisher {
    relay: Relay,
    server_id: String,
    config: Config,
    slot: Option<Slot>,
}

enum Slot {
    Pending {
        id: String,
        key: PendingKey,
        deadline: Instant,
    },
    Ready {
        id: String,
        session: Session,
    },
}

struct Session {
    key: SessionKey,
    stdio: Option<Stdio>,
    last_incoming: Option<u64>,
    next_outgoing: u64,
    bytes: usize,
    idle_deadline: Instant,
}

impl Slot {
    fn id(&self) -> &str {
        match self {
            Slot::Pending { id, .. } | Slot::Ready { id, .. } => id,
        }
    }

    fn expiry(&self) -> (Instant, &'static str) {
        match self {
            Slot::Pending { deadline, .. } => (*deadline, "e2e-confirm-timeout"),
            Slot::Ready { session, .. } => (session.idle_deadline, "session-idle-timeout"),
        }
    }
}

#[allow(
    clippy::large_enum_variant,
    reason = "one transient stack event avoids allocating per relay frame"
)]
enum Event {
    Shutdown,
    Heartbeat,
    ExpireSlot(&'static str),
    Incoming(Result<GatewayToNodeMessage>),
    Child(Result<StdioEvent>),
}

impl Publisher {
    async fn run(mut self, shutdown: impl Future<Output = ()>) -> Result<()> {
        let result = self.dispatch(shutdown).await;
        self.stop_slot().await;
        result
    }

    async fn dispatch(&mut self, shutdown: impl Future<Output = ()>) -> Result<()> {
        tokio::pin!(shutdown);
        let mut output = [0u8; STDOUT_CHUNK];
        let mut heartbeat_tick = interval(HEARTBEAT_INTERVAL);
        heartbeat_tick.set_missed_tick_behavior(MissedTickBehavior::Delay);
        let mut last_ack = Instant::now();
        loop {
            let expiry = self.slot.as_ref().map(Slot::expiry);
            if let Some((deadline, reason)) = expiry
                && Instant::now() >= deadline
            {
                self.reject_current(reason).await?;
                continue;
            }

            let child = match &mut self.slot {
                Some(Slot::Ready { session, .. }) => session.stdio.as_mut(),
                _ => None,
            };
            let input_backpressured = child
                .as_ref()
                .is_some_and(|child| child.input_backpressured());
            let poll_child = async {
                match child {
                    Some(child) => child.next_event(&mut output).await,
                    None => std::future::pending().await,
                }
            };
            let expire_slot = async {
                match expiry {
                    Some((deadline, reason)) => {
                        tokio::time::sleep_until(deadline).await;
                        reason
                    }
                    None => std::future::pending().await,
                }
            };
            let event = tokio::select! {
                _ = &mut shutdown => Event::Shutdown,
                _ = heartbeat_tick.tick() => Event::Heartbeat,
                // Don't accumulate messages while one validated frame waits for stdin.
                incoming = self.relay.receive(), if !input_backpressured => Event::Incoming(incoming),
                reason = expire_slot => Event::ExpireSlot(reason),
                result = poll_child => Event::Child(result),
            };

            match event {
                Event::Shutdown => return Ok(()),
                Event::Heartbeat => {
                    if last_ack.elapsed() >= HEARTBEAT_DEADLINE {
                        return Err(Error("gateway heartbeat acknowledgement timed out"));
                    }
                    let timestamp = SystemTime::now()
                        .duration_since(UNIX_EPOCH)
                        .map_err(|_| Error("invalid local clock"))?;
                    self.relay
                        .send(Up::Heartbeat(Heartbeat {
                            node_id: self.config.node_id.clone(),
                            sent_at_unix_ms: timestamp.as_millis() as i64,
                        }))
                        .await?;
                }
                Event::ExpireSlot(reason) => self.reject_current(reason).await?,
                Event::Incoming(Ok(message)) => {
                    if matches!(&message.payload, Some(Down::HeartbeatAck(ack)) if ack.node_id == self.config.node_id)
                    {
                        last_ack = Instant::now();
                    } else {
                        self.on_message(message.payload).await?;
                    }
                }
                Event::Incoming(Err(error)) => return Err(error),
                Event::Child(Ok(StdioEvent::InputResumed)) => (),
                Event::Child(Ok(StdioEvent::Output(0))) => {
                    self.reject_current("local-mcp-closed").await?
                }
                Event::Child(Ok(StdioEvent::Output(size))) => self.respond(&output[..size]).await?,
                Event::Child(Err(error)) => self.reject_current(error.0).await?,
            }
        }
    }

    async fn on_message(&mut self, payload: Option<Down>) -> Result<()> {
        match payload {
            Some(Down::E2eKeyOffer(offer)) => self.offer(offer).await,
            Some(Down::E2eKeyConfirm(confirm)) => self.confirm(confirm).await,
            Some(Down::Frame(frame)) => self.on_frame(frame).await,
            Some(Down::CloseSession(close)) => {
                if self.is_current(&close.session_id) {
                    self.stop_slot().await;
                }
                Ok(())
            }
            Some(Down::PayloadLimitExceeded(limit)) => {
                if self.is_current(&limit.session_id) {
                    self.reject_current("payload-limit-exceeded").await?;
                }
                Ok(())
            }
            Some(Down::SessionOpened(opened)) => {
                self.reject(opened.session_id, "unsupported-session-open")
                    .await
            }
            Some(Down::E2eNotSupported(failure)) => {
                self.reject(failure.session_id, "e2e-required").await
            }
            Some(Down::AccessDenied(_)) => Err(Error("gateway access denied")),
            // A message this version does not know. The protocol grows by adding messages, and a
            // newer gateway must not take this publisher offline.
            None => Ok(()),
            _ => Err(Error("unsupported gateway control message")),
        }
    }

    async fn offer(&mut self, offer: E2eKeyOffer) -> Result<()> {
        if self.slot.is_some() {
            if self.is_current(&offer.session_id) {
                return self.reject_current("duplicate-key-offer").await;
            }
            return self.reject(offer.session_id, "publisher-busy").await;
        }
        if !valid_id(&offer.session_id) || offer.mcp_server_id != self.server_id {
            return self
                .reject(offer.session_id, "unapproved-publication")
                .await;
        }
        let Ok((answer, key)) = PendingKey::answer(
            &offer,
            &self.config.node_id,
            &self.config.identity,
            &self.config.registration_name,
        ) else {
            return self.reject(offer.session_id, "unsupported-key-offer").await;
        };
        self.relay.send(Up::E2eKeyAnswer(answer)).await?;
        self.slot = Some(Slot::Pending {
            id: offer.session_id,
            key,
            deadline: Instant::now() + HANDSHAKE_TIMEOUT,
        });
        Ok(())
    }

    async fn confirm(&mut self, confirm: E2eKeyConfirm) -> Result<()> {
        if !self.is_current(&confirm.session_id) {
            return self
                .reject(confirm.session_id, "unexpected-key-confirm")
                .await;
        }
        let Some(Slot::Pending { deadline, .. }) = self.slot.as_ref() else {
            return self.reject_current("unexpected-key-confirm").await;
        };
        if Instant::now() >= *deadline {
            return self.reject_current("e2e-confirm-timeout").await;
        }
        // Consume the ephemeral keys before making a session available to start a subprocess.
        let Some(Slot::Pending { id, key, .. }) = self.slot.take() else {
            unreachable!()
        };
        match key.verify(&confirm.confirm_tag) {
            Ok(key) => {
                self.slot = Some(Slot::Ready {
                    id,
                    session: Session {
                        key,
                        stdio: None,
                        last_incoming: None,
                        next_outgoing: 0,
                        bytes: 0,
                        idle_deadline: Instant::now() + self.config.session_idle_timeout,
                    },
                });
                Ok(())
            }
            Err(_) => self.reject(id, "invalid-key-confirm").await,
        }
    }

    async fn on_frame(&mut self, frame: RelayFrame) -> Result<()> {
        if !self.is_current(&frame.session_id) {
            return self.reject(frame.session_id, "e2e-required").await;
        }
        let Some(Slot::Ready { id, session }) = &mut self.slot else {
            return self.reject_current("e2e-required").await;
        };
        // Only authenticated agent input can renew this lease. An orphaned
        // child may keep emitting stdout after the agent stream is gone.
        if Instant::now() >= session.idle_deadline {
            return self.reject_current("session-idle-timeout").await;
        }
        match session.receive(id, &self.server_id, frame, &self.config.launch) {
            Ok(()) => session.idle_deadline = Instant::now() + self.config.session_idle_timeout,
            Err(error) => self.reject_current(error.0).await?,
        }
        Ok(())
    }

    async fn respond(&mut self, output: &[u8]) -> Result<()> {
        let Some(Slot::Ready { id, session }) = &mut self.slot else {
            unreachable!()
        };
        match session.response(id, output) {
            Ok(frame) => self.relay.send(Up::Frame(frame)).await,
            Err(error) => self.reject_current(error.0).await,
        }
    }

    fn is_current(&self, id: &str) -> bool {
        self.slot.as_ref().is_some_and(|slot| slot.id() == id)
    }

    async fn reject(&self, id: String, reason: &'static str) -> Result<()> {
        if valid_id(&id) {
            self.relay
                .send(Up::CloseSession(CloseSession {
                    session_id: id,
                    reason: reason.into(),
                }))
                .await
        } else {
            Err(Error("invalid gateway session identifier"))
        }
    }

    async fn reject_current(&mut self, reason: &'static str) -> Result<()> {
        if let Some(id) = self.slot.as_ref().map(|slot| slot.id().to_owned()) {
            self.stop_slot().await;
            self.reject(id, reason).await?;
        }
        Ok(())
    }

    async fn stop_slot(&mut self) {
        if let Some(Slot::Ready {
            session: Session {
                stdio: Some(child), ..
            },
            ..
        }) = self.slot.take()
        {
            child.stop().await;
        }
    }
}

impl Session {
    fn receive(
        &mut self,
        id: &str,
        server_id: &str,
        frame: RelayFrame,
        launch: &crate::config::Launch,
    ) -> Result<()> {
        if frame.enc != 1 || frame.direction != TO_PUBLISHER || frame.mcp_server_id != server_id {
            return Err(Error("unsupported-relay-frame"));
        }
        let seq = frame.sequence_number;
        if seq > i64::MAX as u64 || seq != self.last_incoming.map_or(0, |last| last + 1) {
            return Err(Error("invalid-sequence"));
        }
        self.account(frame.ciphertext.len())?;
        let plaintext = self
            .key
            .open(id, seq, frame.meta.as_ref(), frame.ciphertext)
            .map_err(|_| Error("invalid-encrypted-frame"))?;
        if plaintext.is_empty()
            || frame
                .meta
                .is_some_and(|meta| meta.payload_bytes != plaintext.len() as u64)
        {
            return Err(Error("invalid-frame-size"));
        }
        self.last_incoming = Some(seq);
        if self.stdio.is_none() {
            self.stdio = Some(Stdio::start(launch).map_err(|_| Error("local-mcp-launch-failed"))?);
        }
        self.stdio.as_mut().expect("stdio was set").write(plaintext)
    }

    fn response(&mut self, id: &str, output: &[u8]) -> Result<RelayFrame> {
        self.account(output.len() + 16)?;
        let seq = self.next_outgoing;
        if seq > i64::MAX as u64 {
            return Err(Error("relay-sequence-exhausted"));
        }
        self.next_outgoing += 1;
        let meta = response_metadata(output);
        let ciphertext = self
            .key
            .seal(id, seq, &meta, output)
            .map_err(|_| Error("cannot-encrypt-frame"))?;
        Ok(RelayFrame {
            session_id: id.into(),
            sequence_number: seq,
            direction: TO_AGENT.into(),
            ciphertext,
            enc: 1,
            meta: Some(meta),
            ..Default::default()
        })
    }

    fn account(&mut self, wire_size: usize) -> Result<()> {
        if wire_size > MAX_WIRE_PAYLOAD || self.bytes + wire_size > MAX_SESSION_BYTES {
            return Err(Error("local-payload-limit"));
        }
        self.bytes += wire_size;
        Ok(())
    }
}

fn response_metadata(output: &[u8]) -> FrameMetadata {
    let mut meta = FrameMetadata {
        payload_bytes: output.len() as u64,
        kind: "chunk".into(),
        category: "other".into(),
        ..Default::default()
    };
    if let Ok(serde_json::Value::Object(message)) = serde_json::from_slice(output)
        && message.contains_key("id")
        && (message.contains_key("result") || message.contains_key("error"))
    {
        meta.kind = "response".into();
        meta.category = "tool_result".into();
    }
    meta
}

fn valid_id(id: &str) -> bool {
    !id.is_empty()
        && id.len() <= 128
        && id
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || b == b'-' || b == b'_')
}

fn node_message(payload: Up) -> NodeToGatewayMessage {
    NodeToGatewayMessage {
        payload: Some(payload),
    }
}

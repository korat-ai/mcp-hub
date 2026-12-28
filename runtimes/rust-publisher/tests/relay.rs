use aes_gcm::{Aes256Gcm, KeyInit, Nonce, Tag, aead::AeadInPlace};
use hkdf::Hkdf;
use hmac::{Hmac, Mac};
use p256::{
    PublicKey,
    ecdh::EphemeralSecret,
    ecdsa::{Signature, VerifyingKey, signature::Verifier},
    elliptic_curve::rand_core::OsRng,
    pkcs8::{DecodePublicKey, EncodePublicKey},
};
use prost::Message;
use serde_json::{Value, json};
use sha2::{Digest, Sha256};
use std::{
    path::{Path, PathBuf},
    time::Duration,
};
use tokio::{
    net::TcpListener,
    process::{Child, Command},
    sync::mpsc,
    time::{sleep, timeout},
};
use tokio_stream::wrappers::{ReceiverStream, TcpListenerStream};
use tonic::{
    Request, Response, Status, Streaming,
    transport::{Identity, Server, ServerTlsConfig},
};

#[allow(clippy::all, dead_code)]
mod wire {
    tonic::include_proto!("korat.relay.v1");
}
use wire::{
    AccessDenied, CloseSession, E2eKeyConfirm, E2eKeyOffer, E2eNotSupported, FrameMetadata,
    GatewayHello, GatewayToNodeMessage, HeartbeatAck, NodeToGatewayMessage, PublishMcpServerAck,
    RelayFrame, SessionOpened,
    gateway_to_node_message::Payload as Down,
    node_gateway_service_server::{NodeGatewayService, NodeGatewayServiceServer},
    node_to_gateway_message::Payload as Up,
};

const NODE: &str = "0123456789abcdef0123456789abcdef";
const SPACE: &str = "synthetic-space";
const SERVER: &str = "synthetic-server";
const SESSION: &str = "synthetic-session";
const BEARER: &str = "synthetic-offline-bearer";

struct Gateway {
    connections: mpsc::Sender<Connection>,
}

#[tonic::async_trait]
impl NodeGatewayService for Gateway {
    type ConnectStream = ReceiverStream<Result<GatewayToNodeMessage, Status>>;

    async fn connect(
        &self,
        request: Request<Streaming<NodeToGatewayMessage>>,
    ) -> Result<Response<Self::ConnectStream>, Status> {
        if request
            .metadata()
            .get("authorization")
            .and_then(|auth| auth.to_str().ok())
            != Some("Bearer synthetic-offline-bearer")
        {
            return Err(Status::unauthenticated(
                "synthetic gateway denied missing or wrong bearer",
            ));
        }
        let (tx, rx) = mpsc::channel(16);
        self.connections
            .send(Connection {
                recv: request.into_inner(),
                send: tx,
            })
            .await
            .map_err(|_| Status::unavailable("test closed"))?;
        Ok(Response::new(ReceiverStream::new(rx)))
    }
}

struct Fixture {
    dir: tempfile::TempDir,
    gateway: String,
    connections: mpsc::Receiver<Connection>,
    gateway_task: tokio::task::JoinHandle<()>,
    session_idle_timeout_seconds: Option<u64>,
}

impl Fixture {
    async fn start() -> Self {
        let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let gateway = format!("https://{}", listener.local_addr().unwrap());
        let dir = tempfile::tempdir().unwrap();
        let cert = rcgen::generate_simple_self_signed(vec!["127.0.0.1".into()]).unwrap();
        std::fs::write(dir.path().join("relay.pem"), cert.cert.pem()).unwrap();
        let tls = ServerTlsConfig::new().identity(Identity::from_pem(
            cert.cert.pem(),
            cert.signing_key.serialize_pem(),
        ));
        let (tx, connections) = mpsc::channel(1);
        let gateway_task = tokio::spawn(async move {
            Server::builder()
                .tls_config(tls)
                .unwrap()
                .add_service(NodeGatewayServiceServer::new(Gateway { connections: tx }))
                .serve_with_incoming(TcpListenerStream::new(listener))
                .await
                .unwrap();
        });
        Self {
            dir,
            gateway,
            connections,
            gateway_task,
            session_idle_timeout_seconds: None,
        }
    }

    fn spawn(
        &self,
        marker: &Path,
        credential: &str,
        deployment: &str,
        expected_space: &str,
    ) -> Child {
        self.spawn_with_args(
            &[marker.to_str().unwrap()],
            credential,
            deployment,
            expected_space,
        )
    }

    fn spawn_with_args(
        &self,
        args: &[&str],
        credential: &str,
        deployment: &str,
        expected_space: &str,
    ) -> Child {
        let path = self.dir.path().join("publisher.json");
        let mut config = json!({
            "gateway": self.gateway, "ca_certificate": self.dir.path().join("relay.pem"),
            "space_id": expected_space, "node_id": NODE, "server_name": "Synthetic Runbooks",
            "executable": env!("CARGO_BIN_EXE_synthetic-runbooks"), "args": args,
            "approval_key_hex": "0123456789abcdef".repeat(4), "approval_revision": deployment
        });
        if let Some(seconds) = self.session_idle_timeout_seconds {
            config["session_idle_timeout_seconds"] = json!(seconds);
        }
        std::fs::write(&path, config.to_string()).unwrap();
        Command::new(env!("CARGO_BIN_EXE_korat-rust-publisher"))
            .arg(path)
            .env("KORAT_RUST_PUBLISHER_BEARER", credential)
            .kill_on_drop(true)
            .spawn()
            .unwrap()
    }

    fn marker(&self) -> PathBuf {
        self.dir.path().join("marker")
    }

    async fn connection(&mut self) -> Connection {
        timeout(Duration::from_secs(8), self.connections.recv())
            .await
            .unwrap()
            .unwrap()
    }
}

impl Drop for Fixture {
    fn drop(&mut self) {
        self.gateway_task.abort();
    }
}

struct Connection {
    recv: Streaming<NodeToGatewayMessage>,
    send: mpsc::Sender<Result<GatewayToNodeMessage, Status>>,
}

impl Connection {
    async fn send(&self, message: Down) {
        self.send
            .send(Ok(GatewayToNodeMessage {
                payload: Some(message),
            }))
            .await
            .unwrap();
    }

    async fn receive(&mut self) -> Up {
        timeout(Duration::from_secs(8), self.recv.message())
            .await
            .expect("publisher reply timed out")
            .unwrap()
            .unwrap()
            .payload
            .unwrap()
    }

    async fn hello(&mut self) {
        let Up::Hello(hello) = self.receive().await else {
            panic!("expected publisher Hello")
        };
        assert_eq!(hello.space_id, SPACE);
        assert_eq!(hello.node_id, NODE);
        assert_eq!(hello.node_kind, "publisher");
        assert_eq!(hello.capabilities, ["e2e-v1"]);
        assert!(hello.node_auth_token.is_empty());
        self.send(Down::Hello(GatewayHello {
            gateway_id: "synthetic-gateway".into(),
            connection_id: "synthetic-connection".into(),
            resolved_space_id: SPACE.into(),
            ..Default::default()
        }))
        .await;
    }

    async fn register(&mut self) -> (String, String) {
        self.hello().await;
        let Up::SyncMcpServers(sync) = self.receive().await else {
            panic!("expected batch registration")
        };
        assert_eq!(sync.node_id, NODE);
        assert_eq!(sync.servers.len(), 1);
        let server = sync.servers.into_iter().next().unwrap();
        assert_eq!(server.transport, "stdio");
        assert!(server.command.starts_with("rust-stdio-v1:"));
        assert!(server.display_name.starts_with("Synthetic Runbooks ["));
        assert!(server.args.is_empty());
        // The hub relies on this to offer the server only where it can be used.
        assert!(server.encrypted_only);
        self.send(Down::PublishMcpServerAck(PublishMcpServerAck {
            request_id: String::new(),
            mcp_server_id: SERVER.into(),
            display_name: server.display_name.clone(),
        }))
        .await;
        self.expect_heartbeat().await;
        (server.display_name, server.command)
    }

    async fn expect_heartbeat(&mut self) {
        let Up::Heartbeat(beat) = self.receive().await else {
            panic!("expected heartbeat")
        };
        assert_eq!(beat.node_id, NODE);
        assert!(beat.sent_at_unix_ms > 0);
        self.send(Down::HeartbeatAck(HeartbeatAck {
            node_id: NODE.into(),
            received_at_unix_ms: beat.sent_at_unix_ms,
        }))
        .await;
    }

    async fn confirm(&mut self, session: &str, valid: bool) -> Agent {
        let secret = EphemeralSecret::random(&mut OsRng);
        let agent_spki = secret.public_key().to_public_key_der().unwrap();
        let salt = [23u8; 16];
        let consumer = "synthetic-consumer";
        self.send(Down::E2eKeyOffer(E2eKeyOffer {
            session_id: session.into(),
            version: 1,
            curve: "p256".into(),
            pub_key: agent_spki.as_bytes().to_vec(),
            salt: salt.to_vec(),
            mcp_server_id: SERVER.into(),
            agent_client_id: consumer.into(),
        }))
        .await;
        let Up::E2eKeyAnswer(answer) = self.receive().await else {
            panic!("expected genuine key answer")
        };
        assert_eq!(
            (
                answer.version,
                answer.curve.as_str(),
                answer.session_id.as_str()
            ),
            (1, "p256", session)
        );
        let transcript = Sha256::new()
            .chain_update(session)
            .chain_update([0])
            .chain_update(consumer)
            .chain_update([0])
            .chain_update(NODE)
            .chain_update([0])
            .chain_update(salt)
            .chain_update(agent_spki.as_bytes())
            .chain_update(&answer.pub_key)
            .finalize();
        let pubkey = PublicKey::from_public_key_der(&answer.pub_key).unwrap();
        let shared = secret.diffie_hellman(&pubkey);
        let mut info = b"korat-relay-e2e-v1".to_vec();
        info.extend_from_slice(&transcript);
        let mut keys = [0u8; 96];
        Hkdf::<Sha256>::new(Some(&salt), shared.raw_secret_bytes())
            .expand(&info, &mut keys)
            .unwrap();
        let confirm = |label: &[u8]| {
            let mut tag = <Hmac<Sha256> as Mac>::new_from_slice(&keys[32..64]).unwrap();
            tag.update(label);
            tag.update(&transcript);
            tag.finalize().into_bytes().to_vec()
        };
        assert_eq!(answer.confirm_tag, confirm(b"publisher-confirm"));
        let identity = PublicKey::from_public_key_der(&answer.identity_key).unwrap();
        let signed = [
            &b"korat-publisher-identity-v1\0"[..],
            &transcript,
            answer.server_name.as_bytes(),
        ]
        .concat();
        VerifyingKey::from(identity)
            .verify(
                &signed,
                &Signature::from_slice(&answer.identity_signature).unwrap(),
            )
            .unwrap();
        assert!(answer.server_name.starts_with("Synthetic Runbooks ["));
        self.send(Down::E2eKeyConfirm(E2eKeyConfirm {
            session_id: session.into(),
            confirm_tag: if valid {
                confirm(b"agent-confirm")
            } else {
                vec![0; 32]
            },
        }))
        .await;
        Agent {
            session: session.into(),
            cipher: Aes256Gcm::new_from_slice(&keys[..32]).unwrap(),
            sent: 0,
            received: 0,
            buffered: Vec::new(),
        }
    }

    async fn expect_close(&mut self, session: &str, reason: &str) {
        let Up::CloseSession(close) = self.receive().await else {
            panic!("expected session close")
        };
        assert_eq!(
            (close.session_id.as_str(), close.reason.as_str()),
            (session, reason)
        );
    }
}

struct Agent {
    session: String,
    cipher: Aes256Gcm,
    sent: u64,
    received: u64,
    buffered: Vec<u8>,
}

impl Agent {
    fn frame(&mut self, data: &[u8]) -> RelayFrame {
        let seq = self.sent;
        self.sent += 1;
        let meta = FrameMetadata {
            kind: "chunk".into(),
            category: "other".into(),
            payload_bytes: data.len() as u64,
            ..Default::default()
        };
        let mut bytes = data.to_vec();
        let (nonce, aad) = wire_crypto(&self.session, 0, seq, &meta);
        let tag = self
            .cipher
            .encrypt_in_place_detached(&nonce, &aad, &mut bytes)
            .unwrap();
        RelayFrame {
            session_id: self.session.clone(),
            direction: "client_to_server".into(),
            sequence_number: seq,
            enc: 1,
            mcp_server_id: SERVER.into(),
            ciphertext: [&tag[..], &bytes].concat(),
            meta: Some(meta),
            ..Default::default()
        }
    }

    async fn send(&mut self, relay: &Connection, data: &[u8]) {
        relay.send(Down::Frame(self.frame(data))).await;
    }

    async fn response(&mut self, relay: &mut Connection) -> Value {
        loop {
            if let Some(end) = self.buffered.iter().position(|byte| *byte == b'\n') {
                return serde_json::from_slice(&self.buffered.drain(..=end).collect::<Vec<_>>())
                    .unwrap();
            }
            let message = relay.receive().await;
            let Up::Frame(frame) = message else {
                panic!("expected encrypted response frame, got {message:?}");
            };
            assert_eq!(
                (frame.enc, frame.direction.as_str(), frame.sequence_number),
                (1, "server_to_client", self.received)
            );
            assert_eq!(frame.session_id, self.session);
            assert!(frame.mcp_server_id.is_empty());
            let meta = frame.meta.unwrap();
            let (nonce, aad) = wire_crypto(&self.session, 1, self.received, &meta);
            self.received += 1;
            let mut bytes = frame.ciphertext;
            let (tag, content) = bytes.split_at_mut(16);
            self.cipher
                .decrypt_in_place_detached(
                    &nonce,
                    &aad,
                    content,
                    &Tag::from(<[u8; 16]>::try_from(&*tag).unwrap()),
                )
                .unwrap();
            assert_eq!(meta.payload_bytes, content.len() as u64);
            self.buffered.extend_from_slice(content);
        }
    }
}

fn wire_crypto(
    session: &str,
    dir: u8,
    seq: u64,
    meta: &FrameMetadata,
) -> (Nonce<aes_gcm::aead::consts::U12>, Vec<u8>) {
    let seq = seq.to_be_bytes();
    let nonce: [u8; 12] = [&[dir, 0, 0, 0], seq.as_slice()]
        .concat()
        .try_into()
        .unwrap();
    let metadata = Sha256::digest(meta.encode_to_vec());
    let aad = [
        b"korat-frame-v1",
        session.as_bytes(),
        &[0, dir],
        &seq,
        &metadata,
    ]
    .concat();
    (nonce.into(), aad)
}

const INIT: &[u8] = b"{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-03-26\",\"capabilities\":{},\"clientInfo\":{\"name\":\"synthetic\",\"version\":\"1\"}}}\r\n";
const LIST: &[u8] = b"{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}\n{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"tools/list\"}\n";
const CALL: &[u8] = b"{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"tools/call\",\"params\":{\"name\":\"read_rollback\",\"arguments\":{}}}\n";

async fn expect_marker(path: &Path, text: &str) {
    timeout(Duration::from_secs(5), async {
        loop {
            if std::fs::read_to_string(path).is_ok_and(|value| value == text) {
                break;
            }
            sleep(Duration::from_millis(25)).await;
        }
    })
    .await
    .expect("MCP fixture did not exit cleanly");
}

#[tokio::test]
async fn tls_relay_stdio_lifecycle() {
    let mut fixture = Fixture::start().await;
    let marker = fixture.marker();
    let mut publisher = fixture.spawn(&marker, BEARER, "v1", SPACE);
    let mut relay = fixture.connection().await;
    relay.register().await;
    assert!(!marker.exists());

    let mut agent = relay.confirm(SESSION, true).await;
    assert!(!marker.exists());
    // Relay boundaries deliberately differ from the stdio boundaries. The first
    // message is split in two, and the next frame contains two full MCP messages.
    agent.send(&relay, &INIT[..17]).await;
    agent.send(&relay, &INIT[17..]).await;
    assert_eq!(
        agent.response(&mut relay).await["result"]["serverInfo"]["name"],
        "synthetic-runbooks"
    );
    agent.send(&relay, LIST).await;
    assert_eq!(
        agent.response(&mut relay).await["result"]["tools"][0]["name"],
        "read_rollback"
    );
    agent.send(&relay, CALL).await;
    assert_eq!(
        agent.response(&mut relay).await["result"]["content"][0]["text"],
        "Release rollback — synthetic checklist"
    );

    relay
        .send(Down::CloseSession(CloseSession {
            session_id: SESSION.into(),
            reason: "revoked".into(),
        }))
        .await;
    expect_marker(&marker, "closed").await;
    let mut agent = relay.confirm("next-session", true).await;
    agent.send(&relay, INIT).await;
    assert_eq!(agent.response(&mut relay).await["id"], 1);
    drop(relay);
    expect_marker(&marker, "closed").await;
    assert!(
        !timeout(Duration::from_secs(8), publisher.wait())
            .await
            .unwrap()
            .unwrap()
            .success()
    );
}

#[tokio::test]
async fn unsupported_or_invalid_input_never_starts_the_child() {
    let mut fixture = Fixture::start().await;
    let marker = fixture.marker();
    let _publisher = fixture.spawn(&marker, BEARER, "v1", SPACE);
    let mut relay = fixture.connection().await;
    relay.register().await;
    relay
        .send(Down::Frame(RelayFrame {
            session_id: SESSION.into(),
            direction: "client_to_server".into(),
            mcp_server_id: SERVER.into(),
            ciphertext: INIT.to_vec(),
            ..Default::default()
        }))
        .await;
    relay.expect_close(SESSION, "e2e-required").await;
    // The declaration is no protection. A gateway that ignores it gets the same refusal, both when
    // it opens a session without a key exchange and when it says that the app has none.
    relay
        .send(Down::SessionOpened(SessionOpened {
            session_id: SESSION.into(),
            ..Default::default()
        }))
        .await;
    relay
        .expect_close(SESSION, "unsupported-session-open")
        .await;
    relay
        .send(Down::E2eNotSupported(E2eNotSupported {
            session_id: SESSION.into(),
            ..Default::default()
        }))
        .await;
    relay.expect_close(SESSION, "e2e-required").await;
    let _ = relay.confirm(SESSION, false).await;
    relay.expect_close(SESSION, "invalid-key-confirm").await;

    let mut agent = relay.confirm(SESSION, true).await;
    let mut frame = agent.frame(INIT);
    frame.meta.as_mut().unwrap().payload_bytes += 1;
    relay.send(Down::Frame(frame)).await;
    relay.expect_close(SESSION, "invalid-encrypted-frame").await;

    let mut agent = relay.confirm(SESSION, true).await;
    let mut frame = agent.frame(INIT);
    frame.mcp_server_id = "other-server".into();
    relay.send(Down::Frame(frame)).await;
    relay.expect_close(SESSION, "unsupported-relay-frame").await;
    assert!(!marker.exists());
}

#[tokio::test]
async fn replay_closes_an_authenticated_session() {
    let mut fixture = Fixture::start().await;
    let marker = fixture.marker();
    let _publisher = fixture.spawn(&marker, BEARER, "v1", SPACE);
    let mut relay = fixture.connection().await;
    relay.register().await;
    let mut agent = relay.confirm(SESSION, true).await;
    let frame = agent.frame(INIT);
    relay.send(Down::Frame(frame.clone())).await;
    assert_eq!(agent.response(&mut relay).await["id"], 1);
    relay.send(Down::Frame(frame)).await;
    relay.expect_close(SESSION, "invalid-sequence").await;
    expect_marker(&marker, "closed").await;
}

#[tokio::test]
async fn a_missing_frame_closes_an_authenticated_session() {
    let mut fixture = Fixture::start().await;
    let marker = fixture.marker();
    let _publisher = fixture.spawn(&marker, BEARER, "v1", SPACE);
    let mut relay = fixture.connection().await;
    relay.register().await;
    let mut agent = relay.confirm(SESSION, true).await;
    // Never delivered: the server must not even start from what comes after it.
    let _ = agent.frame(INIT);
    relay.send(Down::Frame(agent.frame(INIT))).await;
    relay.expect_close(SESSION, "invalid-sequence").await;
    assert!(!marker.exists());
}

#[tokio::test]
async fn rejects_auth_failure_and_mismatched_space_before_publication() {
    let mut fixture = Fixture::start().await;
    let marker = fixture.marker();
    let mut denied = fixture.spawn(&marker, "invalid-bearer", "v1", SPACE);
    assert!(
        !timeout(Duration::from_secs(8), denied.wait())
            .await
            .unwrap()
            .unwrap()
            .success()
    );
    let mut mismatched = fixture.spawn(&marker, BEARER, "v1", SPACE);
    let mut relay = fixture.connection().await;
    assert!(matches!(relay.receive().await, Up::Hello(_)));
    relay
        .send(Down::Hello(GatewayHello {
            gateway_id: "valid-gateway".into(),
            resolved_space_id: "another-space".into(),
            ..Default::default()
        }))
        .await;
    assert!(
        !timeout(Duration::from_secs(8), mismatched.wait())
            .await
            .unwrap()
            .unwrap()
            .success()
    );
    assert!(!matches!(relay.recv.message().await, Ok(Some(_))));
    let mut denied = fixture.spawn(&marker, BEARER, "v1", SPACE);
    let mut relay = fixture.connection().await;
    assert!(matches!(relay.receive().await, Up::Hello(_)));
    relay
        .send(Down::AccessDenied(AccessDenied::default()))
        .await;
    assert!(
        !timeout(Duration::from_secs(8), denied.wait())
            .await
            .unwrap()
            .unwrap()
            .success()
    );
    assert!(!marker.exists());
}

#[tokio::test]
async fn changed_launch_definition_changes_the_catalog_identity() {
    let mut fixture = Fixture::start().await;
    let marker = fixture.marker();
    let _first = fixture.spawn(&marker, BEARER, "v1", SPACE);
    let first = fixture.connection().await.register().await;
    let _same = fixture.spawn(&marker, BEARER, "v1", SPACE);
    let same = fixture.connection().await.register().await;
    assert_eq!(first, same);
    let _changed = fixture.spawn(
        &fixture.dir.path().join("changed-args"),
        BEARER,
        "v1",
        SPACE,
    );
    let changed = fixture.connection().await.register().await;
    assert_ne!(first.0, changed.0);
    assert_ne!(first.1, changed.1);
    let _revised = fixture.spawn(&marker, BEARER, "v2", SPACE);
    let revised = fixture.connection().await.register().await;
    assert_ne!(first.0, revised.0);
    assert_ne!(first.1, revised.1);
    assert!(!marker.exists());
}

#[cfg(unix)]
#[tokio::test]
#[ignore = "resource benchmark requires the separately built reference harness and ps"]
async fn compare_resources() {
    let dotnet =
        std::env::var_os("PUBLISHER_BENCHMARK_DOTNET").expect("set PUBLISHER_BENCHMARK_DOTNET");
    let reference_dll = std::env::var_os("PUBLISHER_BENCHMARK_REFERENCE")
        .expect("set PUBLISHER_BENCHMARK_REFERENCE");
    println!(
        "runtime trial idle_publisher_KiB idle_CPU active_publisher_KiB active_CPU child_KiB child_CPU calls/s"
    );
    for trial in 1..=3 {
        for reference in [false, true] {
            let mut fixture = Fixture::start().await;
            let marker = fixture.marker();
            let mut publisher = if reference {
                Command::new(&dotnet)
                    .arg(&reference_dll)
                    .arg(&fixture.gateway)
                    .arg(fixture.dir.path().join("relay.pem"))
                    .arg(env!("CARGO_BIN_EXE_synthetic-runbooks"))
                    .arg(&marker)
                    .env_remove("KORAT_RUST_PUBLISHER_BEARER")
                    .kill_on_drop(true)
                    .spawn()
                    .unwrap()
            } else {
                fixture.spawn(&marker, BEARER, "benchmark", SPACE)
            };
            let publisher_pid = publisher.id().unwrap();
            let mut relay = fixture.connection().await;
            relay.register().await;
            sleep(Duration::from_secs(2)).await;
            assert!(!marker.exists(), "idle must have no MCP child");
            let idle = process_sample(publisher_pid);

            let mut agent = relay.confirm(SESSION, true).await;
            agent.send(&relay, INIT).await;
            assert_eq!(agent.response(&mut relay).await["id"], 1);
            agent.send(&relay, LIST).await;
            assert_eq!(
                agent.response(&mut relay).await["result"]["tools"][0]["name"],
                "read_rollback"
            );
            agent.send(&relay, CALL).await;
            assert_eq!(
                agent.response(&mut relay).await["result"]["content"][0]["text"],
                "Release rollback — synthetic checklist"
            );
            let child_pid: u32 = std::fs::read_to_string(&marker).unwrap().parse().unwrap();
            let start = std::time::Instant::now();
            for id in 4..1004 {
                let request = format!(
                    "{{\"jsonrpc\":\"2.0\",\"id\":{id},\"method\":\"tools/call\",\"params\":{{\"name\":\"read_rollback\",\"arguments\":{{}}}}}}\n"
                );
                agent.send(&relay, request.as_bytes()).await;
                assert_eq!(agent.response(&mut relay).await["id"], id);
            }
            let calls_per_second = 1000.0 / start.elapsed().as_secs_f64();
            let active = process_sample(publisher_pid);
            let child = process_sample(child_pid);
            let runtime = if reference { ".NET-reference" } else { "Rust" };
            println!("{runtime} {trial} {idle} {active} {child} {calls_per_second:.0}");

            relay
                .send(Down::CloseSession(CloseSession {
                    session_id: SESSION.into(),
                    reason: "benchmark-done".into(),
                }))
                .await;
            expect_marker(&marker, "closed").await;
            drop(relay);
            let _ = timeout(Duration::from_secs(8), publisher.wait())
                .await
                .unwrap()
                .unwrap();
        }
    }
}

#[cfg(unix)]
fn process_sample(pid: u32) -> String {
    let sample = std::process::Command::new("/bin/ps")
        .args(["-o", "rss=,time=", "-p", &pid.to_string()])
        .output()
        .unwrap();
    assert!(sample.status.success());
    String::from_utf8(sample.stdout).unwrap().trim().to_owned()
}

#[cfg(unix)]
#[tokio::test]
async fn close_kills_and_reaps_an_mcp_that_ignores_eof() {
    let mut fixture = Fixture::start().await;
    let marker = fixture.marker();
    let _publisher = fixture.spawn_with_args(
        &[marker.to_str().unwrap(), "--hang-on-close"],
        BEARER,
        "v1",
        SPACE,
    );
    let mut relay = fixture.connection().await;
    relay.register().await;
    let mut agent = relay.confirm(SESSION, true).await;
    agent.send(&relay, INIT).await;
    assert_eq!(agent.response(&mut relay).await["id"], 1);
    let pid = std::fs::read_to_string(&marker).unwrap();
    relay
        .send(Down::CloseSession(CloseSession {
            session_id: SESSION.into(),
            reason: "revoked".into(),
        }))
        .await;
    timeout(Duration::from_secs(5), async {
        loop {
            if !std::process::Command::new("/bin/ps")
                .args(["-p", &pid])
                .output()
                .unwrap()
                .status
                .success()
            {
                break;
            }
            sleep(Duration::from_millis(25)).await;
        }
    })
    .await
    .expect("uncooperative MCP child was not reaped");
    assert_eq!(std::fs::read_to_string(&marker).unwrap(), pid);
}

#[tokio::test]
async fn silent_agent_disconnect_expires_unstarted_and_active_sessions() {
    let mut fixture = Fixture::start().await;
    fixture.session_idle_timeout_seconds = Some(2);
    let marker = fixture.marker();
    let _publisher = fixture.spawn(&marker, BEARER, "v1", SPACE);
    let mut relay = fixture.connection().await;
    relay.register().await;

    let _unstarted = relay.confirm("unstarted", true).await;
    relay
        .expect_close("unstarted", "session-idle-timeout")
        .await;
    assert!(!marker.exists());

    // Only the agent disconnected. The simulated gateway stream stays open and
    // intentionally never delivers CloseSession for either orphan.
    let mut active = relay.confirm("active", true).await;
    active.send(&relay, INIT).await;
    assert_eq!(active.response(&mut relay).await["id"], 1);
    sleep(Duration::from_millis(1_250)).await;
    active.send(&relay, LIST).await;
    assert_eq!(active.response(&mut relay).await["id"], 2);
    let renewed = tokio::time::Instant::now();
    relay.expect_close("active", "session-idle-timeout").await;
    assert!(renewed.elapsed() >= Duration::from_secs(1));
    expect_marker(&marker, "closed").await;

    let mut next = relay.confirm("next", true).await;
    next.send(&relay, INIT).await;
    assert_eq!(next.response(&mut relay).await["id"], 1);
}

#[tokio::test]
async fn gateway_sized_payload_refusal_preserves_the_publisher_stream() {
    let mut fixture = Fixture::start().await;
    let marker = fixture.marker();
    let _publisher = fixture.spawn(&marker, BEARER, "v1", SPACE);
    let mut relay = fixture.connection().await;
    relay.register().await;

    let mut oversized = relay.confirm(SESSION, true).await;
    // Ciphertext reaches the gateway's advertised limit after the 16-byte
    // tag. The protobuf envelope adds more bytes than that ciphertext limit.
    let data = vec![b' '; 16 * 1024 * 1024 - 16];
    oversized.send(&relay, &data).await;
    relay.expect_close(SESSION, "local-payload-limit").await;
    assert!(!marker.exists());

    let mut next = relay.confirm("after-refusal", true).await;
    next.send(&relay, INIT).await;
    assert_eq!(next.response(&mut relay).await["id"], 1);
}

#[tokio::test]
async fn message_of_a_newer_gateway_is_ignored() {
    let mut fixture = Fixture::start().await;
    let marker = fixture.marker();
    let _publisher = fixture.spawn(&marker, BEARER, "v1", SPACE);
    let mut relay = fixture.connection().await;
    relay.register().await;

    // A message kind this build does not know decodes to an empty payload.
    relay
        .send
        .send(Ok(GatewayToNodeMessage { payload: None }))
        .await
        .unwrap();

    let mut agent = relay.confirm(SESSION, true).await;
    agent.send(&relay, INIT).await;
    assert_eq!(agent.response(&mut relay).await["id"], 1);
}

async fn send_padded_calls(agent: &mut Agent, relay: &Connection, count: u32) {
    for id in 2..2 + count {
        let call = json!({
            "jsonrpc": "2.0", "id": id, "method": "tools/call",
            "params": {"name": "read_rollback", "arguments": {}}
        });
        let mut framed_call = vec![b' '; 256 * 1024];
        framed_call.extend_from_slice(call.to_string().as_bytes());
        framed_call.push(b'\n');
        agent.send(relay, &framed_call).await;
    }
}

#[tokio::test]
async fn temporarily_full_stdin_resumes_in_order_while_stdout_flows() {
    let mut fixture = Fixture::start().await;
    let marker = fixture.marker();
    let gate = fixture.dir.path().join("allow-stdin");
    let _publisher = fixture.spawn_with_args(
        &[
            marker.to_str().unwrap(),
            "--gate-stdin",
            gate.to_str().unwrap(),
        ],
        BEARER,
        "v1",
        SPACE,
    );
    let mut relay = fixture.connection().await;
    relay.register().await;
    let mut agent = relay.confirm(SESSION, true).await;
    agent.send(&relay, INIT).await;
    assert_eq!(agent.response(&mut relay).await["id"], 1);

    let call_count = 12;
    send_padded_calls(&mut agent, &relay, call_count).await;
    timeout(Duration::from_secs(4), async {
        // The fixture is still refusing to read stdin. Its progress messages
        // must get out while frames wait behind the full write queue.
        loop {
            let progress = agent.response(&mut relay).await;
            if progress["params"]["data"]["gated"]
                .as_u64()
                .is_some_and(|count| count >= 24)
            {
                break;
            }
        }
    })
    .await
    .expect("stdout stopped flowing under stdin backpressure");
    std::fs::write(&gate, b"resume").unwrap();
    for id in 2..2 + call_count {
        let reply = loop {
            let message = agent.response(&mut relay).await;
            if message.get("id").is_some() {
                break message;
            }
        };
        assert_eq!(reply["id"], id);
    }
    relay
        .send(Down::CloseSession(CloseSession {
            session_id: SESSION.into(),
            reason: "test-complete".into(),
        }))
        .await;
    expect_marker(&marker, "closed").await;
}

#[tokio::test]
async fn stalled_stdin_times_out_without_losing_the_publisher() {
    let mut fixture = Fixture::start().await;
    let marker = fixture.marker();
    let gate = fixture.dir.path().join("allow-stdin");
    let _publisher = fixture.spawn_with_args(
        &[
            marker.to_str().unwrap(),
            "--gate-stdin",
            gate.to_str().unwrap(),
        ],
        BEARER,
        "v1",
        SPACE,
    );
    let mut relay = fixture.connection().await;
    relay.register().await;
    let mut agent = relay.confirm(SESSION, true).await;
    agent.send(&relay, INIT).await;
    assert_eq!(agent.response(&mut relay).await["id"], 1);
    send_padded_calls(&mut agent, &relay, 12).await;
    timeout(Duration::from_secs(8), async {
        loop {
            match relay.receive().await {
                Up::Frame(_) => (),
                Up::CloseSession(close) => {
                    assert_eq!(close.session_id, SESSION);
                    assert!(matches!(
                        close.reason.as_str(),
                        "local-mcp-input-timeout" | "local-mcp-input-backpressure-timeout"
                    ));
                    break;
                }
                message => panic!("unexpected message before write deadline: {message:?}"),
            }
        }
    })
    .await
    .expect("publisher failed to enforce input timeout");
    // Remaining data queued by the gateway after the refusal belongs to the
    // previous session. A later publication handshake still succeeds.
    relay
        .send(Down::CloseSession(CloseSession {
            session_id: SESSION.into(),
            reason: "gateway-received-refusal".into(),
        }))
        .await;
    while let Ok(Ok(Some(message))) =
        timeout(Duration::from_millis(150), relay.recv.message()).await
    {
        assert!(
            matches!(message.payload, Some(Up::CloseSession(CloseSession { session_id, .. })) if session_id == SESSION)
        );
    }
    let mut next = relay.confirm("after-write-timeout", true).await;
    next.send(&relay, INIT).await;
    assert_eq!(next.response(&mut relay).await["id"], 1);
}

#[tokio::test]
async fn unsolicited_stdio_output_cannot_extend_the_agent_idle_deadline() {
    let mut fixture = Fixture::start().await;
    fixture.session_idle_timeout_seconds = Some(3);
    let marker = fixture.marker();
    let gate = fixture.dir.path().join("allow-stdin");
    let _publisher = fixture.spawn_with_args(
        &[
            marker.to_str().unwrap(),
            "--gate-stdin",
            gate.to_str().unwrap(),
        ],
        BEARER,
        "v1",
        SPACE,
    );
    let mut relay = fixture.connection().await;
    relay.register().await;
    let mut agent = relay.confirm(SESSION, true).await;
    agent.send(&relay, INIT).await;
    assert_eq!(agent.response(&mut relay).await["id"], 1);

    let output_frames = timeout(Duration::from_secs(7), async {
        let mut output_frames = 0;
        loop {
            match relay.receive().await {
                Up::Frame(_) => output_frames += 1,
                Up::CloseSession(close) => {
                    assert_eq!(close.session_id, SESSION);
                    assert_eq!(close.reason, "session-idle-timeout");
                    break output_frames;
                }
                message => panic!("unexpected message while observing idle publisher: {message:?}"),
            }
        }
    })
    .await
    .expect("stdio output kept the orphaned session alive");
    assert!(
        output_frames > 1,
        "fixture must emit output while the agent is idle"
    );
}

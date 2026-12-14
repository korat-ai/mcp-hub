use crate::{Error, Result, config::Launch};
use process_wrap::tokio::{ChildWrapper, CommandWrap, KillOnDrop};
use std::{process::Stdio as Pipe, time::Duration};
use tokio::{
    io::{AsyncReadExt, AsyncWriteExt},
    process::{ChildStdout, Command},
    sync::mpsc,
    task::JoinHandle,
    time::{Instant, sleep_until, timeout},
};

const STDIN_QUEUE: usize = 4;
const STDIN_TIMEOUT: Duration = Duration::from_secs(5);
const CLOSE_GRACE: Duration = Duration::from_millis(300);
const REAP_TIMEOUT: Duration = Duration::from_secs(2);

pub struct Stdio {
    process: Option<Box<dyn ChildWrapper>>,
    stdin: mpsc::Sender<Vec<u8>>,
    stdout: ChildStdout,
    writer: JoinHandle<Result<()>>,
    pending: Option<PendingInput>,
}

struct PendingInput {
    data: Vec<u8>,
    deadline: Instant,
}

pub enum StdioEvent {
    InputResumed,
    Output(usize),
}

impl Stdio {
    pub fn start(launch: &Launch) -> Result<Self> {
        launch.verify()?;
        let mut command = Command::new(&launch.executable);
        command
            .args(&launch.args)
            .env_clear()
            .current_dir(
                launch
                    .executable
                    .parent()
                    .ok_or(Error("invalid executable path"))?,
            )
            .stdin(Pipe::piped())
            .stdout(Pipe::piped())
            .stderr(Pipe::null());
        #[cfg(windows)]
        if let Some(system_root) = std::env::var_os("SystemRoot") {
            command.env("SystemRoot", system_root);
        }

        let mut launcher = CommandWrap::from(command);
        launcher.wrap(KillOnDrop);
        #[cfg(unix)]
        launcher.wrap(process_wrap::tokio::ProcessGroup::leader());
        #[cfg(windows)]
        {
            // CREATE_NO_WINDOW, plus a kill-on-close job assigned before the child resumes.
            launcher.wrap(process_wrap::tokio::CreationFlags(0x0800_0000));
            launcher.wrap(process_wrap::tokio::JobObject);
        }

        let mut process = launcher
            .spawn()
            .map_err(|_| Error("approved MCP failed to start"))?;
        let mut child_stdin = process.stdin().take().expect("stdio was piped");
        let stdout = process.stdout().take().expect("stdio was piped");
        let (stdin, mut requests) = mpsc::channel::<Vec<u8>>(STDIN_QUEUE);
        let writer = tokio::spawn(async move {
            while let Some(bytes) = requests.recv().await {
                timeout(STDIN_TIMEOUT, child_stdin.write_all(&bytes))
                    .await
                    .map_err(|_| Error("local-mcp-input-timeout"))?
                    .map_err(|_| Error("local-mcp-input-closed"))?;
            }
            Ok(())
        });
        Ok(Self {
            process: Some(process),
            stdin,
            stdout,
            writer,
            pending: None,
        })
    }

    pub fn input_backpressured(&self) -> bool {
        self.pending.is_some()
    }

    pub fn write(&mut self, data: Vec<u8>) -> Result<()> {
        debug_assert!(
            self.pending.is_none(),
            "relay input must pause while stdin is full"
        );
        match self.stdin.try_send(data) {
            Ok(()) => Ok(()),
            Err(mpsc::error::TrySendError::Full(data)) => {
                self.pending = Some(PendingInput {
                    data,
                    deadline: Instant::now() + STDIN_TIMEOUT,
                });
                Ok(())
            }
            Err(mpsc::error::TrySendError::Closed(_)) => Err(Error("local-mcp-input-closed")),
        }
    }

    pub async fn next_event(&mut self, buffer: &mut [u8]) -> Result<StdioEvent> {
        let pending_deadline = self.pending.as_ref().map(|pending| pending.deadline);
        let input_deadline = async {
            match pending_deadline {
                Some(deadline) => sleep_until(deadline).await,
                None => std::future::pending().await,
            }
        };
        tokio::select! {
            biased;
            result = &mut self.writer => {
                result.unwrap_or(Err(Error("local-mcp-input-closed")))?;
                Err(Error("local-mcp-input-closed"))
            }
            _ = input_deadline => Err(Error("local-mcp-input-backpressure-timeout")),
            permit = self.stdin.reserve(), if pending_deadline.is_some() => {
                let permit = permit.map_err(|_| Error("local-mcp-input-closed"))?;
                let pending = self.pending.take().expect("pending input has a deadline");
                permit.send(pending.data);
                Ok(StdioEvent::InputResumed)
            }
            output = self.stdout.read(buffer) => output
                .map(StdioEvent::Output)
                .map_err(|_| Error("local-mcp-output-closed")),
        }
    }

    pub async fn stop(mut self) {
        let Some(mut process) = self.process.take() else {
            return;
        };
        self.writer.abort();
        // Releasing the writer drops stdin. A well-behaved MCP exits on EOF.
        let grace = timeout(CLOSE_GRACE, process.wait()).await;
        // Stop the group or job even if its leader exited first.
        let _ = process.start_kill();
        if !matches!(grace, Ok(Ok(_))) {
            let _ = timeout(REAP_TIMEOUT, process.wait()).await;
        }
    }
}

impl Drop for Stdio {
    fn drop(&mut self) {
        self.writer.abort();
        if let Some(process) = self.process.as_mut() {
            let _ = process.start_kill();
        }
    }
}

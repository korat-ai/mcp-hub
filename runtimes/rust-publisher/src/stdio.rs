use crate::{Error, Result, config::Launch};
use process_wrap::tokio::{ChildWrapper, CommandWrap, KillOnDrop};
use std::{io, process::Stdio as Pipe, time::Duration};
use tokio::{
    io::{AsyncReadExt, AsyncWriteExt},
    process::{ChildStdout, Command},
    sync::mpsc,
    task::JoinHandle,
    time::timeout,
};

const STDIN_QUEUE: usize = 4;
const STDIN_TIMEOUT: Duration = Duration::from_secs(5);
const CLOSE_GRACE: Duration = Duration::from_millis(300);
const REAP_TIMEOUT: Duration = Duration::from_secs(2);

pub struct Stdio {
    process: Option<Box<dyn ChildWrapper>>,
    stdin: mpsc::Sender<Vec<u8>>,
    stdout: ChildStdout,
    writer: JoinHandle<()>,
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
                let result = timeout(STDIN_TIMEOUT, child_stdin.write_all(&bytes)).await;
                if !matches!(result, Ok(Ok(()))) {
                    break;
                }
            }
        });
        Ok(Self {
            process: Some(process),
            stdin,
            stdout,
            writer,
        })
    }

    pub fn write(&self, data: Vec<u8>) -> Result<()> {
        self.stdin
            .try_send(data)
            .map_err(|_| Error("MCP input unavailable"))
    }

    pub async fn read(&mut self, buffer: &mut [u8]) -> io::Result<usize> {
        tokio::select! {
            result = self.stdout.read(buffer) => result,
            _ = &mut self.writer => Err(io::Error::other("MCP input closed")),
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

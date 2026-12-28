mod config;
mod crypto;
mod publisher;
mod stdio;

#[allow(clippy::all)]
mod wire {
    tonic::include_proto!("korat.relay.v1");
}

use std::{fmt, path::PathBuf};
use zeroize::Zeroizing;

#[derive(Debug)]
struct Error(&'static str);

impl fmt::Display for Error {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(self.0)
    }
}

type Result<T> = std::result::Result<T, Error>;

#[tokio::main(flavor = "current_thread")]
async fn main() -> std::process::ExitCode {
    if let Err(error) = run().await {
        eprintln!("rust-publisher: {error}");
        return std::process::ExitCode::FAILURE;
    }
    std::process::ExitCode::SUCCESS
}

async fn run() -> Result<()> {
    let mut args = std::env::args_os().skip(1);
    let config = args
        .next()
        .ok_or(Error("usage: korat-rust-publisher CONFIG.json"))?;
    if config == "--help" && args.len() == 0 {
        println!("Usage: korat-rust-publisher CONFIG.json");
        return Ok(());
    }
    if args.len() != 0 {
        return Err(Error("usage: korat-rust-publisher CONFIG.json"));
    }
    let config = config::Config::read(PathBuf::from(config))?;
    // What a person compares with the key that a connector shows.
    println!("Publisher key: {}", config.identity.fingerprint());
    let bearer = Zeroizing::new(
        std::env::var("KORAT_RUST_PUBLISHER_BEARER")
            .map_err(|_| Error("KORAT_RUST_PUBLISHER_BEARER is required"))?,
    );
    publisher::publish(config, bearer, shutdown_signal()).await
}

async fn shutdown_signal() {
    #[cfg(unix)]
    if let Ok(mut terminate) =
        tokio::signal::unix::signal(tokio::signal::unix::SignalKind::terminate())
    {
        tokio::select! {
            _ = tokio::signal::ctrl_c() => (),
            _ = terminate.recv() => (),
        }
        return;
    }
    let _ = tokio::signal::ctrl_c().await;
}

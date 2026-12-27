use crate::{Error, Result, crypto::Identity};
use hmac::{Hmac, Mac};
use serde::Deserialize;
use sha2::{Digest, Sha256};
use std::{fs::File, io::Read, path::PathBuf, time::Duration};
use zeroize::Zeroizing;

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct LocalConfig {
    gateway: String,
    ca_certificate: Option<PathBuf>,
    space_id: String,
    node_id: String,
    server_name: String,
    executable: PathBuf,
    #[serde(default)]
    args: Vec<String>,
    approval_key_hex: String,
    #[serde(default)]
    approval_revision: String,
    #[serde(default = "default_session_idle_timeout_seconds")]
    session_idle_timeout_seconds: u64,
}

fn default_session_idle_timeout_seconds() -> u64 {
    120
}

pub struct Config {
    pub gateway: String,
    pub ca_certificate: Option<PathBuf>,
    pub space_id: String,
    pub node_id: String,
    pub registration_name: String,
    pub registration_command: String,
    pub session_idle_timeout: Duration,
    pub launch: Launch,
    pub identity: Identity,
}

pub struct Launch {
    pub executable: PathBuf,
    pub args: Vec<String>,
    hash: [u8; 32],
}

impl Config {
    pub fn read(path: PathBuf) -> Result<Self> {
        let mut bytes = Zeroizing::new(Vec::new());
        File::open(path)
            .and_then(|file| file.take(65_537).read_to_end(&mut bytes))
            .map_err(|_| Error("cannot read local publisher config"))?;
        if bytes.len() > 65_536 {
            return Err(Error("publisher config exceeds 64 KiB"));
        }
        let local: LocalConfig =
            serde_json::from_slice(&bytes).map_err(|_| Error("invalid publisher config"))?;
        Self::validate(local)
    }

    fn validate(local: LocalConfig) -> Result<Self> {
        let key_hex = Zeroizing::new(local.approval_key_hex);
        let mut key = Zeroizing::new([0u8; 32]);
        hex::decode_to_slice(key_hex.as_bytes(), &mut *key)
            .map_err(|_| Error("approval_key_hex must contain 32 random bytes in hex"))?;
        if key.iter().all(|&byte| byte == 0) {
            return Err(Error(
                "approval_key_hex must contain 32 random bytes in hex",
            ));
        }
        if local.node_id.len() != 32
            || !local.node_id.bytes().all(|b| b.is_ascii_hexdigit())
            || local.node_id.bytes().all(|b| b == b'0')
        {
            return Err(Error(
                "node_id must be a dedicated, nonzero UUID in 32-digit hex",
            ));
        }
        if local.space_id.is_empty() || local.space_id.len() > 128 {
            return Err(Error("expected space_id is missing or too long"));
        }
        if local.server_name.trim().is_empty()
            || local.server_name.len() > 64
            || local.server_name.chars().any(char::is_control)
        {
            return Err(Error(
                "server_name must be 1 to 64 bytes without control characters",
            ));
        }
        if !(1..=900).contains(&local.session_idle_timeout_seconds) {
            return Err(Error(
                "session_idle_timeout_seconds must be between 1 and 900",
            ));
        }
        if !local.executable.is_absolute() || local.args.iter().any(|arg| arg.contains('\0')) {
            return Err(Error(
                "an absolute approved executable and valid local args are required",
            ));
        }
        let executable = local
            .executable
            .canonicalize()
            .map_err(|_| Error("cannot resolve approved executable"))?;
        if cfg!(windows)
            && !executable
                .extension()
                .and_then(|extension| extension.to_str())
                .is_some_and(|extension| extension.eq_ignore_ascii_case("exe"))
        {
            return Err(Error("Windows publisher requires a native .exe"));
        }
        let executable_text = executable
            .to_str()
            .ok_or(Error("approved executable path must be Unicode"))?;
        let hash = executable_hash(&executable)?;
        // The relay never receives the path or arguments. Keyed hashing also avoids exposing
        // guesses about private path or argument values to someone who sees the catalog.
        let definition = Zeroizing::new(
            serde_json::to_vec(&(
                executable_text,
                &local.args,
                &local.approval_revision,
                &hash,
            ))
            .map_err(|_| Error("cannot encode approved definition"))?,
        );
        let mut mac = Hmac::<Sha256>::new_from_slice(&*key)
            .map_err(|_| Error("cannot bind approved definition"))?;
        mac.update(b"rust-stdio-v1\0");
        mac.update(&definition);
        let descriptor = hex::encode(mac.finalize().into_bytes());
        // Name as well as command changes. An existing Disabled registration may acknowledge
        // its old definition unchanged, so a different definition must get a different server id.
        let registration_name = format!("{} [{}]", local.server_name, &descriptor[..32]);

        Ok(Self {
            gateway: local.gateway,
            ca_certificate: local.ca_certificate,
            space_id: local.space_id,
            node_id: local.node_id.to_ascii_lowercase(),
            registration_name,
            registration_command: format!("rust-stdio-v1:{descriptor}"),
            session_idle_timeout: Duration::from_secs(local.session_idle_timeout_seconds),
            identity: Identity::derive(&key)?,
            launch: Launch {
                executable,
                args: local.args,
                hash,
            },
        })
    }
}

impl Launch {
    pub fn verify(&self) -> Result<()> {
        if executable_hash(&self.executable)? != self.hash {
            return Err(Error(
                "approved executable changed; restart to register its new definition",
            ));
        }
        Ok(())
    }
}

fn executable_hash(path: &std::path::Path) -> Result<[u8; 32]> {
    let mut file = File::open(path).map_err(|_| Error("cannot open approved executable"))?;
    if !file
        .metadata()
        .map_err(|_| Error("cannot inspect approved executable"))?
        .is_file()
    {
        return Err(Error("approved executable must be a regular file"));
    }
    let mut hash = Sha256::new();
    std::io::copy(&mut file, &mut hash).map_err(|_| Error("cannot hash approved executable"))?;
    Ok(hash.finalize().into())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn changed_executable_rejects_a_lazy_launch_and_changes_definition() {
        let dir = tempfile::tempdir().unwrap();
        let executable = dir.path().join("approved-mcp.exe");
        let config = || LocalConfig {
            gateway: "https://unused.example".into(),
            ca_certificate: None,
            space_id: "synthetic-space".into(),
            node_id: "0123456789abcdef0123456789abcdef".into(),
            server_name: "Synthetic MCP".into(),
            executable: executable.clone(),
            args: vec!["local-argument".into()],
            approval_key_hex: "0123456789abcdef".repeat(4),
            approval_revision: String::new(),
            session_idle_timeout_seconds: default_session_idle_timeout_seconds(),
        };
        std::fs::write(&executable, b"original-v1").unwrap();
        let approved = Config::validate(config()).unwrap();
        assert!(approved.launch.verify().is_ok());
        std::fs::write(&executable, b"modified-v2").unwrap();
        assert!(approved.launch.verify().is_err());
        let updated = Config::validate(config()).unwrap();
        assert_ne!(approved.registration_name, updated.registration_name);
        assert_ne!(approved.registration_command, updated.registration_command);
        assert!(updated.launch.verify().is_ok());
    }
}

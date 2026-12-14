use crate::wire::{E2eKeyAnswer, E2eKeyOffer, FrameMetadata};
use crate::{Error, Result};
use aes_gcm::{Aes256Gcm, KeyInit, Nonce, Tag, aead::AeadInPlace};
use hkdf::Hkdf;
use hmac::{Hmac, Mac};
use p256::{
    PublicKey,
    ecdh::EphemeralSecret,
    elliptic_curve::rand_core::OsRng,
    pkcs8::{DecodePublicKey, EncodePublicKey},
};
use prost::Message;
use sha2::{Digest, Sha256};
use zeroize::Zeroizing;

const CONFIRM_PUBLISHER: &[u8] = b"publisher-confirm";
const CONFIRM_AGENT: &[u8] = b"agent-confirm";
const P256: &str = "p256";
const TAG_BYTES: usize = 16;
pub const CLIENT_TO_SERVER: u8 = 0;
pub const SERVER_TO_CLIENT: u8 = 1;

pub struct PendingKey {
    key: Zeroizing<[u8; 32]>,
    confirm_key: Zeroizing<[u8; 32]>,
    transcript: [u8; 32],
}

impl PendingKey {
    pub fn answer(offer: &E2eKeyOffer, node_id: &str) -> Result<(E2eKeyAnswer, Self)> {
        if offer.version != 1
            || offer.curve != P256
            || offer.salt.len() != 16
            || offer.pub_key.is_empty()
            || offer.pub_key.len() > 128
            || offer.agent_client_id.len() > 128
            || offer.agent_client_id.contains('\0')
        {
            return Err(Error("unsupported E2E key offer"));
        }
        let peer =
            PublicKey::from_public_key_der(&offer.pub_key).map_err(|_| Error("invalid E2E key"))?;
        let secret = EphemeralSecret::random(&mut OsRng);
        let public = secret
            .public_key()
            .to_public_key_der()
            .map_err(|_| Error("cannot encode local E2E key"))?;
        let transcript = transcript(offer, node_id, public.as_bytes());
        let shared = secret.diffie_hellman(&peer);
        let pending = Self::derive(shared.raw_secret_bytes(), &offer.salt, transcript)?;
        let answer = E2eKeyAnswer {
            session_id: offer.session_id.clone(),
            version: 1,
            curve: P256.into(),
            pub_key: public.as_bytes().to_vec(),
            confirm_tag: pending
                .confirm(CONFIRM_PUBLISHER)
                .finalize()
                .into_bytes()
                .to_vec(),
            // The relay fills publisher_node_id for the agent.
            ..Default::default()
        };
        Ok((answer, pending))
    }

    fn derive(shared: &[u8], salt: &[u8], transcript: [u8; 32]) -> Result<Self> {
        let hkdf = Hkdf::<Sha256>::new(Some(salt), shared);
        let mut keys = Zeroizing::new([0u8; 96]);
        let mut info = b"korat-relay-e2e-v1".to_vec();
        info.extend_from_slice(&transcript);
        hkdf.expand(&info, &mut *keys)
            .map_err(|_| Error("E2E derivation failed"))?;
        let mut key = Zeroizing::new([0u8; 32]);
        key.copy_from_slice(&keys[..32]);
        let mut confirm_key = Zeroizing::new([0u8; 32]);
        confirm_key.copy_from_slice(&keys[32..64]);
        Ok(Self {
            key,
            confirm_key,
            transcript,
        })
    }

    fn confirm(&self, label: &[u8]) -> Hmac<Sha256> {
        let mut mac = <Hmac<Sha256> as Mac>::new_from_slice(&*self.confirm_key)
            .expect("HMAC accepts 32-byte keys");
        mac.update(label);
        mac.update(&self.transcript);
        mac
    }

    pub fn verify(self, tag: &[u8]) -> Result<SessionKey> {
        self.confirm(CONFIRM_AGENT)
            .verify_slice(tag)
            .map_err(|_| Error("invalid E2E confirmation"))?;
        Ok(SessionKey(self.key))
    }
}

fn transcript(offer: &E2eKeyOffer, publisher_id: &str, public_key: &[u8]) -> [u8; 32] {
    let mut hash = Sha256::new();
    for name in [&offer.session_id, &offer.agent_client_id] {
        hash.update(name.as_bytes());
        hash.update([0]);
    }
    hash.update(publisher_id.as_bytes());
    hash.update([0]);
    hash.update(&offer.salt);
    hash.update(&offer.pub_key);
    hash.update(public_key);
    hash.finalize().into()
}

pub struct SessionKey(Zeroizing<[u8; 32]>);

impl SessionKey {
    pub fn open(
        &self,
        session_id: &str,
        seq: u64,
        meta: Option<&FrameMetadata>,
        mut wire: Vec<u8>,
    ) -> Result<Vec<u8>> {
        if wire.len() < TAG_BYTES {
            return Err(Error("invalid encrypted relay frame"));
        }
        let (tag, ciphertext) = wire.split_at_mut(TAG_BYTES);
        let nonce = nonce(CLIENT_TO_SERVER, seq);
        let tag = Tag::from(<[u8; TAG_BYTES]>::try_from(&*tag).expect("tag length checked"));
        Aes256Gcm::new_from_slice(&*self.0)
            .expect("AES-256 accepts 32-byte keys")
            .decrypt_in_place_detached(
                &nonce,
                &aad(session_id, CLIENT_TO_SERVER, seq, meta),
                ciphertext,
                &tag,
            )
            .map_err(|_| Error("invalid encrypted relay frame"))?;
        wire.drain(..TAG_BYTES);
        Ok(wire)
    }

    pub fn seal(
        &self,
        session_id: &str,
        seq: u64,
        meta: &FrameMetadata,
        plaintext: &[u8],
    ) -> Result<Vec<u8>> {
        let mut wire = vec![0; TAG_BYTES];
        wire.extend_from_slice(plaintext);
        let (tag, ciphertext) = wire.split_at_mut(TAG_BYTES);
        let nonce = nonce(SERVER_TO_CLIENT, seq);
        let sealed_tag = Aes256Gcm::new_from_slice(&*self.0)
            .expect("AES-256 accepts 32-byte keys")
            .encrypt_in_place_detached(
                &nonce,
                &aad(session_id, SERVER_TO_CLIENT, seq, Some(meta)),
                ciphertext,
            )
            .map_err(|_| Error("cannot encrypt relay frame"))?;
        tag.copy_from_slice(&sealed_tag);
        Ok(wire)
    }
}

fn nonce(direction: u8, seq: u64) -> Nonce<aes_gcm::aead::consts::U12> {
    let mut nonce = [0; 12];
    nonce[0] = direction;
    nonce[4..].copy_from_slice(&seq.to_be_bytes());
    nonce.into()
}

fn aad(session_id: &str, direction: u8, seq: u64, meta: Option<&FrameMetadata>) -> Vec<u8> {
    let mut aad = b"korat-frame-v1".to_vec();
    aad.extend_from_slice(session_id.as_bytes());
    aad.extend_from_slice(&[0, direction]);
    aad.extend_from_slice(&seq.to_be_bytes());
    aad.extend_from_slice(&Sha256::digest(
        meta.map(Message::encode_to_vec).unwrap_or_default(),
    ));
    aad
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn reference_aes_gcm_vectors() {
        let vectors: serde_json::Value = serde_json::from_str(include_str!(
            "../../../protocol/test-vectors/e2e-cipher.json"
        ))
        .unwrap();
        for case in vectors["cases"].as_array().unwrap() {
            let key: [u8; 32] = hex::decode(case["key_hex"].as_str().unwrap())
                .unwrap()
                .try_into()
                .unwrap();
            let session_key = SessionKey(Zeroizing::new(key));
            let wire = hex::decode(case["wire_hex"].as_str().unwrap()).unwrap();
            let session_id = case["session_id"].as_str().unwrap();
            let seq = case["seq"].as_u64().unwrap();

            // Use the normative direction byte for both publisher and agent cases.
            // The negative vectors supply an alternate direction for authenticated open.
            let dir = case["open_with_dir"]
                .as_str()
                .or(case["dir"].as_str())
                .unwrap();
            let direction = u8::from_str_radix(dir.trim_start_matches("0x"), 16).unwrap();
            let tag = Tag::from(<[u8; 16]>::try_from(&wire[..16]).unwrap());
            let mut ciphertext = wire[16..].to_vec();
            let result = Aes256Gcm::new_from_slice(&*session_key.0)
                .unwrap()
                .decrypt_in_place_detached(
                    &nonce(direction, seq),
                    &aad(session_id, direction, seq, None),
                    &mut ciphertext,
                    &tag,
                );
            if case["expect"] == "decrypt_error" {
                assert!(result.is_err(), "{}", case["name"]);
            } else {
                result.unwrap();
                assert_eq!(
                    ciphertext,
                    case["plaintext_utf8"].as_str().unwrap().as_bytes()
                );
            }
        }
    }
}

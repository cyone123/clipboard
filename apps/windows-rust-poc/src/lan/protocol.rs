use super::*;
use base64::{Engine, engine::general_purpose::STANDARD};
use ring::{
    rand::{SecureRandom, SystemRandom},
    signature,
};
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::collections::HashSet;

pub const LIMIT: u64 = 9007199254740991;
pub const CHUNK: usize = 262144;
pub const MAX_IMAGE: usize = 25 * 1024 * 1024;

pub fn b64(data: impl AsRef<[u8]>) -> String {
    STANDARD.encode(data)
}
pub fn bytes(s: &str) -> Result<Vec<u8>> {
    Ok(STANDARD.decode(s)?)
}
pub fn hash(data: impl AsRef<[u8]>) -> String {
    hex::encode(Sha256::digest(data))
}
pub fn random(n: usize) -> String {
    let mut data = vec![0; n];
    SystemRandom::new().fill(&mut data).expect("Windows RNG");
    hex::encode(data)
}
pub fn valid(s: &str, n: usize) -> bool {
    s.len() == n
        && s.bytes()
            .all(|b| b.is_ascii_digit() || (b'a'..=b'f').contains(&b))
}
pub fn field<'a>(v: &'a Value, k: &str) -> Result<&'a str> {
    v[k].as_str().context("missing field")
}
pub fn number(v: &Value, k: &str) -> Result<u64> {
    v[k].as_u64().filter(|x| *x <= LIMIT).context("number")
}
pub fn proof(target: &str, action: &str, nonce: &str, body: &str) -> String {
    format!(
        "clip-request-v1\n{target}\n{action}\n{nonce}\n{}",
        hash(body)
    )
}

// Reject duplicate keys before JSON is converted to a map.
pub fn parse(data: &[u8]) -> Result<Value> {
    parse_json::<LIMIT>(data)
}
pub fn parse_json<const MAX: u64>(data: &[u8]) -> Result<Value> {
    use serde::de::{self, DeserializeSeed, Deserializer, MapAccess, SeqAccess, Visitor};
    struct Json<const B: u64>(u8);
    impl<'de, const B: u64> DeserializeSeed<'de> for Json<B> {
        type Value = Value;
        fn deserialize<D: Deserializer<'de>>(self, d: D) -> std::result::Result<Value, D::Error> {
            if self.0 > 16 {
                return Err(de::Error::custom("depth"));
            }
            d.deserialize_any(self)
        }
    }
    impl<'de, const B: u64> Visitor<'de> for Json<B> {
        type Value = Value;
        fn expecting(&self, f: &mut std::fmt::Formatter) -> std::fmt::Result {
            f.write_str("LAN JSON")
        }
        fn visit_map<M: MapAccess<'de>>(self, mut m: M) -> std::result::Result<Value, M::Error> {
            let mut out = serde_json::Map::new();
            while let Some(k) = m.next_key::<String>()? {
                if out
                    .insert(k, m.next_value_seed(Json::<B>(self.0 + 1))?)
                    .is_some()
                {
                    return Err(de::Error::custom("duplicate"));
                }
            }
            Ok(Value::Object(out))
        }
        fn visit_seq<S: SeqAccess<'de>>(self, mut s: S) -> std::result::Result<Value, S::Error> {
            let mut a = Vec::new();
            while let Some(v) = s.next_element_seed(Json::<B>(self.0 + 1))? {
                a.push(v)
            }
            Ok(Value::Array(a))
        }
        fn visit_u64<E: de::Error>(self, v: u64) -> std::result::Result<Value, E> {
            if v > B {
                return Err(E::custom("integer"));
            }
            Ok(v.into())
        }
        fn visit_str<E>(self, v: &str) -> std::result::Result<Value, E> {
            Ok(v.into())
        }
        fn visit_bool<E>(self, v: bool) -> std::result::Result<Value, E> {
            Ok(v.into())
        }
        fn visit_unit<E>(self) -> std::result::Result<Value, E> {
            Ok(Value::Null)
        }
    }
    let mut d = serde_json::Deserializer::from_slice(data);
    let v = Json::<MAX>(0).deserialize(&mut d)?;
    d.end()?;
    Ok(v)
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct Hello {
    pub protocol_version: u8,
    pub device_id: String,
    pub name: String,
    pub public_key: String,
    #[serde(default)]
    pub listen_port: u16,
}
impl Hello {
    pub fn read(v: Value) -> Result<Self> {
        let h: Self = serde_json::from_value(v)?;
        ensure!(
            h.protocol_version == 1
                && valid(&h.device_id, 32)
                && (1..=80).contains(&h.name.encode_utf16().count())
                && !h.name.chars().any(char::is_control)
        );
        ensure!(h.listen_port == 0 || h.listen_port >= 1024);
        h.key()?;
        Ok(h)
    }
    fn key(&self) -> Result<Vec<u8>> {
        use x509_parser::{prelude::FromDer, x509::SubjectPublicKeyInfo};
        let der = bytes(&self.public_key)?;
        let (tail, spki) = SubjectPublicKeyInfo::from_der(&der).map_err(|_| anyhow!("key"))?;
        ensure!(
            tail.is_empty()
                && spki.algorithm.algorithm.to_id_string() == "1.2.840.10045.2.1"
                && spki
                    .algorithm
                    .parameters
                    .as_ref()
                    .and_then(|x| x.as_oid().ok())
                    .is_some_and(|o| o.to_id_string() == "1.2.840.10045.3.1.7")
        );
        Ok(spki.subject_public_key.data.to_vec())
    }
    pub fn verify(&self, target: &str, action: &str, v: &Value) -> Result<Value> {
        let nonce = field(v, "nonce")?;
        let body = field(v, "body")?;
        ensure!(v["deviceId"] == self.device_id && v.as_object().is_some_and(|o| o.len() == 4));
        signature::UnparsedPublicKey::new(&signature::ECDSA_P256_SHA256_ASN1, self.key()?)
            .verify(
                proof(target, action, nonce, body).as_bytes(),
                &bytes(field(v, "signature")?)?,
            )
            .map_err(|_| anyhow!("signature"))?;
        if action.starts_with("file-v2-") {
            parse_json::<{ i64::MAX as u64 }>(body.as_bytes())
        } else {
            parse(body.as_bytes())
        }
    }
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct Change {
    pub protocol_version: u8,
    pub op_id: String,
    pub origin_device_id: String,
    pub seq: u64,
    pub logical_counter: u64,
    pub kind: String,
    pub content_id: String,
    pub lifecycles: Vec<String>,
    pub copied_at: u64,
    pub favorite: bool,
    pub payload_hash: Option<String>,
    pub byte_size: usize,
    pub mime: Option<String>,
    pub width: u32,
    pub height: u32,
    pub representation: Option<String>,
}
impl Change {
    pub fn read(v: Value) -> Result<Self> {
        ensure!(v.as_object().is_some_and(|o| o.len() == 16));
        let c: Self = serde_json::from_value(v)?;
        c.check()?;
        Ok(c)
    }
    pub fn digest(&self) -> &str {
        self.content_id.split_once(':').unwrap().1
    }
    pub fn check(&self) -> Result<()> {
        ensure!(
            self.protocol_version == 1
                && valid(&self.op_id, 32)
                && valid(&self.origin_device_id, 32)
        );
        ensure!(
            (1..=LIMIT).contains(&self.seq)
                && (1..=LIMIT).contains(&self.logical_counter)
                && self.copied_at <= LIMIT
        );
        let (ty, digest) = self.content_id.split_once(':').context("content")?;
        ensure!(matches!(ty, "text" | "image") && valid(digest, 64));
        ensure!(
            (1..=256).contains(&self.lifecycles.len())
                && self.lifecycles.iter().all(|x| valid(x, 32))
                && self.lifecycles.iter().collect::<HashSet<_>>().len() == self.lifecycles.len()
        );
        if self.kind == "upsert" {
            ensure!(self.lifecycles.len() == 1 && self.payload_hash.as_deref() == Some(digest));
            if ty == "text" {
                ensure!(
                    (1..=1048576).contains(&self.byte_size)
                        && self.mime.as_deref() == Some("text/plain")
                        && self.width == 0
                        && self.height == 0
                        && self.representation.is_none()
                );
            } else {
                ensure!(
                    (1..=104857600).contains(&self.byte_size)
                        && matches!(
                            self.mime.as_deref(),
                            Some("image/png" | "image/jpeg" | "image/webp")
                        )
                        && (1..=40000000).contains(&(self.width as u64 * self.height as u64))
                        && matches!(
                            self.representation.as_deref(),
                            Some("normalized" | "original")
                        )
                );
            }
        } else {
            ensure!(
                matches!(self.kind.as_str(), "delete" | "touch" | "favorite")
                    && self.payload_hash.is_none()
                    && self.byte_size == 0
                    && self.mime.is_none()
                    && self.width == 0
                    && self.height == 0
                    && self.representation.is_none()
            );
        }
        Ok(())
    }
}

pub fn context(session: &str, server: &Hello, client: &Hello) -> String {
    b64(format!(
        "clip-pair-v1\n{session}\n{}\n{}\n{}\n{}",
        server.device_id, server.public_key, client.device_id, client.public_key
    ))
}
pub fn commit(ctx: &str, nonce: &str) -> String {
    hash(format!("clip-commit-v1\n{ctx}\n{nonce}"))
}
pub fn code(ctx: &str, server: &str, client: &str) -> String {
    let h = Sha256::digest(format!("clip-sas-v1\n{ctx}\n{server}\n{client}"));
    format!(
        "{:06}",
        u32::from_be_bytes(h[..4].try_into().unwrap()) % 1_000_000
    )
}

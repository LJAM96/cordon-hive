use std::io::{self, Read, Write};

use serde::Serialize;
use serde::de::DeserializeOwned;
use thiserror::Error;

use crate::constants::MAX_IPC_MESSAGE_BYTES;
use crate::dto::IpcEnvelope;

#[derive(Debug, Error)]
pub enum IpcFramingError {
    #[error("IPC frame header truncated or end of stream")]
    TruncatedHeader,
    #[error("invalid IPC frame length {0}; allowed range is 1..={MAX_IPC_MESSAGE_BYTES}")]
    InvalidFrameLength(i32),
    #[error("malformed IPC JSON: {0}")]
    Json(#[from] serde_json::Error),
    #[error("IPC envelope is missing required fields")]
    MissingRequiredFields,
    #[error("IPC I/O error: {0}")]
    Io(#[from] io::Error),
}

pub fn encode_envelope_frame(envelope: &IpcEnvelope) -> Result<Vec<u8>, IpcFramingError> {
    let payload = serde_json::to_vec(envelope)?;
    if payload.is_empty() || payload.len() > MAX_IPC_MESSAGE_BYTES {
        return Err(IpcFramingError::InvalidFrameLength(
            i32::try_from(payload.len()).unwrap_or(i32::MAX),
        ));
    }

    let len = payload.len() as i32;
    let mut frame = Vec::with_capacity(4 + payload.len());
    frame.extend_from_slice(&len.to_le_bytes());
    frame.extend_from_slice(&payload);
    Ok(frame)
}

pub fn write_envelope<W: Write>(
    writer: &mut W,
    envelope: &IpcEnvelope,
) -> Result<(), IpcFramingError> {
    let frame = encode_envelope_frame(envelope)?;
    writer.write_all(&frame)?;
    writer.flush()?;
    Ok(())
}

pub fn read_envelope<R: Read>(reader: &mut R) -> Result<Option<IpcEnvelope>, IpcFramingError> {
    let mut header = [0u8; 4];
    let mut read = 0usize;
    while read < 4 {
        let n = reader.read(&mut header[read..])?;
        if n == 0 {
            if read == 0 {
                return Ok(None);
            }
            return Err(IpcFramingError::TruncatedHeader);
        }
        read += n;
    }

    let length = i32::from_le_bytes(header);
    if length <= 0 || length as usize > MAX_IPC_MESSAGE_BYTES {
        return Err(IpcFramingError::InvalidFrameLength(length));
    }

    let mut buffer = vec![0u8; length as usize];
    reader.read_exact(&mut buffer)?;

    let envelope: IpcEnvelope = serde_json::from_slice(&buffer)?;
    if envelope.message_type.trim().is_empty() {
        return Err(IpcFramingError::MissingRequiredFields);
    }

    Ok(Some(envelope))
}

pub fn serialize_payload<T: Serialize>(value: &T) -> Result<String, IpcFramingError> {
    Ok(serde_json::to_string(value)?)
}

pub fn deserialize_payload<T: DeserializeOwned>(raw_json: &str) -> Result<T, IpcFramingError> {
    if raw_json.trim().is_empty() {
        return Err(IpcFramingError::MissingRequiredFields);
    }
    Ok(serde_json::from_str(raw_json)?)
}

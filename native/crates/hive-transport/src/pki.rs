#[cfg(windows)]
use std::ptr;

use base64::Engine;
use base64::engine::general_purpose::STANDARD as BASE64;
use sha2::{Digest, Sha256};

use crate::TransportError;

/// Normalizes a certificate thumbprint by stripping whitespace and colons and uppercasing hex.
pub fn normalize_thumbprint(raw: &str) -> Option<String> {
    let cleaned: String = raw
        .chars()
        .filter(|c| !c.is_whitespace() && *c != ':')
        .map(|c| c.to_ascii_uppercase())
        .collect();
    if cleaned.is_empty() {
        None
    } else {
        Some(cleaned)
    }
}

/// Formats public DER certificate bytes as PEM (public certificate only; never exports private keys).
pub fn encode_certificate_pem(der_bytes: &[u8]) -> String {
    let b64 = BASE64.encode(der_bytes);
    let mut out = String::from("-----BEGIN CERTIFICATE-----\n");
    for chunk in b64.as_bytes().chunks(64) {
        out.push_str(std::str::from_utf8(chunk).unwrap_or(""));
        out.push('\n');
    }
    out.push_str("-----END CERTIFICATE-----");
    out
}

#[cfg(windows)]
mod win32_pki {
    use super::*;
    use windows_sys::Win32::Security::Cryptography::{
        BCRYPT_PKCS1_PADDING_INFO, BCRYPT_SHA256_ALGORITHM, CERT_CONTEXT, CERT_FIND_SHA1_HASH,
        CERT_NCRYPT_KEY_SPEC, CERT_STORE_OPEN_EXISTING_FLAG, CERT_STORE_PROV_SYSTEM_W,
        CERT_STORE_READONLY_FLAG, CERT_SYSTEM_STORE_CURRENT_USER, CERT_SYSTEM_STORE_LOCAL_MACHINE,
        CRYPT_ACQUIRE_ALLOW_NCRYPT_KEY_FLAG, CRYPT_ACQUIRE_SILENT_FLAG, CRYPT_INTEGER_BLOB,
        CertCloseStore, CertFindCertificateInStore, CertFreeCertificateContext, CertOpenStore,
        CryptAcquireCertificatePrivateKey, CryptReleaseContext, HCERTSTORE,
        HCRYPTPROV_OR_NCRYPT_KEY_HANDLE, NCRYPT_ALGORITHM_GROUP_PROPERTY, NCRYPT_KEY_HANDLE,
        NCRYPT_PAD_PKCS1_FLAG, NCRYPT_SILENT_FLAG, NCryptFreeObject, NCryptGetProperty,
        NCryptSignHash,
    };

    struct CertStoreGuard(HCERTSTORE);
    impl Drop for CertStoreGuard {
        fn drop(&mut self) {
            if !self.0.is_null() {
                // SAFETY: HCERTSTORE was returned by CertOpenStore.
                unsafe { CertCloseStore(self.0, 0) };
            }
        }
    }

    pub struct ClientCertContext {
        pub(crate) ctx: *const CERT_CONTEXT,
        pub(crate) thumbprint: String,
    }

    // SAFETY: Read-only CERT_CONTEXT pointers are safe to pass across threads into WinHTTP/CNG
    // and are released deterministically via CertFreeCertificateContext on Drop.
    unsafe impl Send for ClientCertContext {}
    unsafe impl Sync for ClientCertContext {}

    impl Drop for ClientCertContext {
        fn drop(&mut self) {
            if !self.ctx.is_null() {
                // SAFETY: `self.ctx` is owned by this struct and freed once.
                unsafe { CertFreeCertificateContext(self.ctx) };
            }
        }
    }

    impl ClientCertContext {
        /// Wraps an owned `*const CERT_CONTEXT` returned by CryptoAPI.
        ///
        /// # Safety
        /// `ctx` must be a valid non-null pointer whose reference count is owned by the caller.
        pub unsafe fn from_owned_raw(ctx: *const CERT_CONTEXT) -> Self {
            // SAFETY: Caller guarantees valid CERT_CONTEXT.
            let encoded = unsafe {
                std::slice::from_raw_parts((*ctx).pbCertEncoded, (*ctx).cbCertEncoded as usize)
            };
            let sha1_thumb = compute_sha1_thumbprint(encoded);
            Self {
                ctx,
                thumbprint: sha1_thumb,
            }
        }

        pub fn thumbprint(&self) -> &str {
            &self.thumbprint
        }

        pub fn export_certificate_pem(&self) -> String {
            // SAFETY: `self.ctx` is valid for the lifetime of ClientCertContext.
            let encoded = unsafe {
                std::slice::from_raw_parts(
                    (*self.ctx).pbCertEncoded,
                    (*self.ctx).cbCertEncoded as usize,
                )
            };
            encode_certificate_pem(encoded)
        }
    }

    fn compute_sha1_thumbprint(der: &[u8]) -> String {
        use windows_sys::Win32::Security::Cryptography::{
            CALG_SHA1, CryptCreateHash, CryptDestroyHash, CryptGetHashParam, CryptHashData,
            HP_HASHVAL,
        };
        // Wait: use Win32 CryptAcquireContext / or pure constant-free BCryptHash? Actually Windows
        // CALG_SHA1 is only needed here if we don't add a sha1 crate; let's use CryptAcquireContextW
        // NULL provider (PROV_RSA_FULL, CRYPT_VERIFYCONTEXT).
        use windows_sys::Win32::Security::Cryptography::{
            CRYPT_VERIFYCONTEXT, CryptAcquireContextW, PROV_RSA_FULL,
        };

        let mut prov = 0usize;
        // SAFETY: Acquires stateless verification context.
        if unsafe {
            CryptAcquireContextW(
                &mut prov,
                ptr::null(),
                ptr::null(),
                PROV_RSA_FULL,
                CRYPT_VERIFYCONTEXT,
            )
        } == 0
        {
            return String::new();
        }
        let mut h_hash = 0usize;
        let mut out = [0u8; 20];
        let mut out_len = out.len() as u32;
        if unsafe { CryptCreateHash(prov, CALG_SHA1, 0, 0, &mut h_hash) } != 0 {
            if unsafe { CryptHashData(h_hash, der.as_ptr(), der.len() as u32, 0) } != 0 {
                let _ = unsafe {
                    CryptGetHashParam(h_hash, HP_HASHVAL, out.as_mut_ptr(), &mut out_len, 0)
                };
            }
            unsafe { CryptDestroyHash(h_hash) };
        }
        unsafe { CryptReleaseContext(prov, 0) };
        hex::encode_upper(out)
    }

    pub fn find_client_certificate(thumbprint: &str) -> Result<ClientCertContext, TransportError> {
        let normalized = normalize_thumbprint(thumbprint).ok_or_else(|| {
            TransportError::Configuration("Certificate thumbprint is empty.".into())
        })?;

        let hash_bytes = hex::decode(&normalized).map_err(|_| {
            TransportError::Configuration("Certificate thumbprint must be valid hex.".into())
        })?;
        if hash_bytes.len() != 20 {
            return Err(TransportError::Configuration(
                "SHA-1 certificate thumbprint must be 40 hex characters (20 bytes).".into(),
            ));
        }

        let my_wide: Vec<u16> = "MY\0".encode_utf16().collect();
        let mut blob = CRYPT_INTEGER_BLOB {
            cbData: hash_bytes.len() as u32,
            pbData: hash_bytes.as_ptr() as *mut u8,
        };

        let mut fallback: Option<ClientCertContext> = None;

        for store_loc in [
            CERT_SYSTEM_STORE_LOCAL_MACHINE,
            CERT_SYSTEM_STORE_CURRENT_USER,
        ] {
            let flags = store_loc | CERT_STORE_READONLY_FLAG | CERT_STORE_OPEN_EXISTING_FLAG;
            // SAFETY: Valid UTF-16 store name `"MY"` and read-only system store flags.
            let store = unsafe {
                CertOpenStore(
                    CERT_STORE_PROV_SYSTEM_W,
                    0,
                    0,
                    flags,
                    my_wide.as_ptr().cast(),
                )
            };
            if store.is_null() {
                continue;
            }
            let _store_guard = CertStoreGuard(store);

            let mut prev: *const CERT_CONTEXT = ptr::null();
            loop {
                // SAFETY: Iterates matching SHA-1 hash certificates; `CertFindCertificateInStore` frees `prev`.
                let found = unsafe {
                    CertFindCertificateInStore(
                        store,
                        0x0001_0001, // X509_ASN_ENCODING | PKCS_7_ASN_ENCODING
                        0,
                        CERT_FIND_SHA1_HASH,
                        (&mut blob as *mut CRYPT_INTEGER_BLOB).cast(),
                        prev,
                    )
                };
                prev = found;
                if found.is_null() {
                    break;
                }

                if has_private_key(found) {
                    return Ok(ClientCertContext {
                        ctx: found,
                        thumbprint: normalized,
                    });
                }

                if fallback.is_none() {
                    // Duplicate? `found` will be freed on next CertFindCertificateInStore unless we break;
                    // duplicate context cleanly or stop loop after keeping fallback when no next match.
                    // Simplest safe approach: duplicate isn't needed if we keep `prev` only when continuing;
                    // actually CertFindCertificateInStore frees `prev` on the *next* iteration! So check
                    // without storing raw `found` past next call unless duplicated, or call CertDuplicateCertificateContext.
                    let dup = unsafe {
                        windows_sys::Win32::Security::Cryptography::CertDuplicateCertificateContext(
                            found,
                        )
                    };
                    if !dup.is_null() {
                        fallback = Some(ClientCertContext {
                            ctx: dup,
                            thumbprint: normalized.clone(),
                        });
                    }
                }
            }
        }

        fallback.ok_or_else(|| {
            TransportError::Configuration(format!(
                "Configured client certificate '{normalized}' was not found in StoreName.My."
            ))
        })
    }

    fn has_private_key(ctx: *const CERT_CONTEXT) -> bool {
        let mut handle: HCRYPTPROV_OR_NCRYPT_KEY_HANDLE = 0;
        let mut key_spec: u32 = 0;
        let mut caller_free = 0i32;
        // SAFETY: Queries non-exportable/exportable key silently without UI prompts.
        let ok = unsafe {
            CryptAcquireCertificatePrivateKey(
                ctx,
                CRYPT_ACQUIRE_SILENT_FLAG | CRYPT_ACQUIRE_ALLOW_NCRYPT_KEY_FLAG,
                ptr::null(),
                &mut handle,
                &mut key_spec,
                &mut caller_free,
            )
        };
        if ok != 0 {
            release_acquired_key(handle, key_spec, caller_free != 0);
            true
        } else {
            false
        }
    }

    fn release_acquired_key(
        handle: HCRYPTPROV_OR_NCRYPT_KEY_HANDLE,
        key_spec: u32,
        caller_free: bool,
    ) {
        if !caller_free || handle == 0 {
            return;
        }
        if key_spec == CERT_NCRYPT_KEY_SPEC {
            // SAFETY: Handle came from CryptAcquireCertificatePrivateKey with CERT_NCRYPT_KEY_SPEC.
            unsafe { NCryptFreeObject(handle) };
        } else {
            // SAFETY: Handle is an HCRYPTPROV owned by caller.
            unsafe { CryptReleaseContext(handle, 0) };
        }
    }

    /// Signs the canonical PoP challenge in place using Windows CNG/CryptoAPI without
    /// ever exporting the private key (supports non-exportable hardware/TPM/KSP keys).
    pub fn sign_enrollment_pop(
        cert: &ClientCertContext,
        token_hash: &str,
        hostname: &str,
    ) -> Result<String, TransportError> {
        let challenge = hive_protocol::signing::build_enrollment_pop_challenge(
            token_hash,
            hostname,
            cert.thumbprint(),
        );
        let digest = Sha256::digest(challenge.as_bytes());

        let mut handle: HCRYPTPROV_OR_NCRYPT_KEY_HANDLE = 0;
        let mut key_spec: u32 = 0;
        let mut caller_free = 0i32;
        // SAFETY: Resolves private key handle bound to certificate in Windows key store.
        let ok = unsafe {
            CryptAcquireCertificatePrivateKey(
                cert.ctx,
                CRYPT_ACQUIRE_SILENT_FLAG | CRYPT_ACQUIRE_ALLOW_NCRYPT_KEY_FLAG,
                ptr::null(),
                &mut handle,
                &mut key_spec,
                &mut caller_free,
            )
        };
        if ok == 0 || handle == 0 {
            return Err(TransportError::Configuration(
                "Certificate does not have an accessible private key in Windows key store.".into(),
            ));
        }

        let res = if key_spec == CERT_NCRYPT_KEY_SPEC {
            sign_with_ncrypt(handle, &digest)
        } else {
            Err(TransportError::Configuration(
                "Legacy CryptoAPI-only private keys require CNG KSP migration for PoP signing."
                    .into(),
            ))
        };

        release_acquired_key(handle, key_spec, caller_free != 0);
        res
    }

    fn sign_with_ncrypt(
        key_handle: NCRYPT_KEY_HANDLE,
        sha256_digest: &[u8],
    ) -> Result<String, TransportError> {
        let mut alg_buf = [0u16; 32];
        let mut bytes_written: u32 = 0;
        // SAFETY: Reads NCRYPT_ALGORITHM_GROUP_PROPERTY into fixed stack UTF-16 buffer.
        let status = unsafe {
            NCryptGetProperty(
                key_handle,
                NCRYPT_ALGORITHM_GROUP_PROPERTY,
                alg_buf.as_mut_ptr().cast(),
                (alg_buf.len() * 2) as u32,
                &mut bytes_written,
                0,
            )
        };
        if status != 0 {
            return Err(TransportError::Configuration(format!(
                "NCryptGetProperty(AlgorithmGroup) failed: 0x{status:08X}"
            )));
        }
        let u16_len = (bytes_written as usize / 2).min(alg_buf.len());
        let alg_group = String::from_utf16_lossy(&alg_buf[..u16_len])
            .trim_end_matches('\0')
            .to_string();

        if alg_group.eq_ignore_ascii_case("RSA") {
            let mut pad_info = BCRYPT_PKCS1_PADDING_INFO {
                pszAlgId: BCRYPT_SHA256_ALGORITHM,
            };
            ncrypt_sign_raw(
                key_handle,
                (&mut pad_info as *mut BCRYPT_PKCS1_PADDING_INFO).cast(),
                sha256_digest,
                NCRYPT_PAD_PKCS1_FLAG | NCRYPT_SILENT_FLAG,
            )
        } else if alg_group.eq_ignore_ascii_case("ECDSA") {
            ncrypt_sign_raw(key_handle, ptr::null(), sha256_digest, NCRYPT_SILENT_FLAG)
        } else {
            Err(TransportError::Configuration(format!(
                "Unsupported CNG key algorithm group '{alg_group}'; expected RSA or ECDSA."
            )))
        }
    }

    fn ncrypt_sign_raw(
        key_handle: NCRYPT_KEY_HANDLE,
        padding_info: *const std::ffi::c_void,
        digest: &[u8],
        flags: u32,
    ) -> Result<String, TransportError> {
        let mut sig_len: u32 = 0;
        // SAFETY: Two-call pattern to query exact signature byte length first.
        let status1 = unsafe {
            NCryptSignHash(
                key_handle,
                padding_info,
                digest.as_ptr(),
                digest.len() as u32,
                ptr::null_mut(),
                0,
                &mut sig_len,
                flags,
            )
        };
        if status1 != 0 || sig_len == 0 {
            return Err(TransportError::Configuration(format!(
                "NCryptSignHash size query failed: 0x{status1:08X}"
            )));
        }

        let mut sig_buf = vec![0u8; sig_len as usize];
        let mut actual_len: u32 = 0;
        // SAFETY: `sig_buf` has capacity `sig_len` bytes from first call.
        let status2 = unsafe {
            NCryptSignHash(
                key_handle,
                padding_info,
                digest.as_ptr(),
                digest.len() as u32,
                sig_buf.as_mut_ptr(),
                sig_len,
                &mut actual_len,
                flags,
            )
        };
        if status2 != 0 {
            return Err(TransportError::Configuration(format!(
                "NCryptSignHash failed: 0x{status2:08X}"
            )));
        }
        sig_buf.truncate(actual_len as usize);
        Ok(BASE64.encode(sig_buf))
    }
}

#[cfg(windows)]
pub use win32_pki::{ClientCertContext, find_client_certificate, sign_enrollment_pop};

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn normalize_thumbprint_strips_spaces_and_colons() {
        assert_eq!(
            normalize_thumbprint(" ab:cd:ef 01 23 "),
            Some("ABCDEF0123".to_string())
        );
        assert_eq!(normalize_thumbprint("   :  "), None);
    }

    #[cfg(windows)]
    #[test]
    fn missing_thumbprint_fails_cleanly() {
        let err = match find_client_certificate("0000000000000000000000000000000000000000") {
            Ok(_) => panic!("expected missing cert error"),
            Err(e) => e,
        };
        assert!(matches!(err, TransportError::Configuration(_)));
    }

    #[cfg(windows)]
    #[test]
    fn windows_cng_ephemeral_ecdsa_p256_pop_signs_and_verifies() {
        use p256::ecdsa::signature::Verifier;
        use p256::ecdsa::{Signature, VerifyingKey};
        use p256::pkcs8::DecodePublicKey;
        use windows_sys::Win32::Security::Cryptography::{
            CERT_CREATE_SELFSIGN_NO_SIGN, CERT_NCRYPT_KEY_SPEC, CRYPT_KEY_PROV_INFO,
            CertCreateSelfSignCertificate, MS_KEY_STORAGE_PROVIDER, NCRYPT_ECDSA_P256_ALGORITHM,
            NCRYPT_OVERWRITE_KEY_FLAG, NCRYPT_SILENT_FLAG, NCryptCreatePersistedKey,
            NCryptDeleteKey, NCryptFinalizeKey, NCryptFreeObject, NCryptOpenStorageProvider,
        };

        struct TempCngKey {
            prov: usize,
            key: usize,
        }
        impl Drop for TempCngKey {
            fn drop(&mut self) {
                if self.key != 0 {
                    // Deletes the ephemeral persisted key from user KSP so test leaves zero state.
                    unsafe { NCryptDeleteKey(self.key, 0) };
                }
                if self.prov != 0 {
                    unsafe { NCryptFreeObject(self.prov) };
                }
            }
        }

        let mut prov = 0usize;
        let s_prov = unsafe { NCryptOpenStorageProvider(&mut prov, MS_KEY_STORAGE_PROVIDER, 0) };
        assert_eq!(
            s_prov, 0,
            "NCryptOpenStorageProvider failed: 0x{s_prov:08X}"
        );

        let key_name_str = format!("CordonHiveR2Test_{}\0", uuid::Uuid::new_v4().simple());
        let key_name: Vec<u16> = key_name_str.encode_utf16().collect();
        let mut key = 0usize;
        let s_key = unsafe {
            NCryptCreatePersistedKey(
                prov,
                &mut key,
                NCRYPT_ECDSA_P256_ALGORITHM,
                key_name.as_ptr(),
                0,
                NCRYPT_OVERWRITE_KEY_FLAG,
            )
        };
        let _guard = TempCngKey { prov, key };
        assert_eq!(s_key, 0, "NCryptCreatePersistedKey failed: 0x{s_key:08X}");
        assert_eq!(unsafe { NCryptFinalizeKey(key, NCRYPT_SILENT_FLAG) }, 0);

        // Minimal X.509 CN DER subject name encoded via CertStrToNameW.
        let subj_text: Vec<u16> = "CN=SYNTH-CNG-TEST\0".encode_utf16().collect();
        let mut name_buf = [0u8; 128];
        let mut name_len = name_buf.len() as u32;
        let name_ok = unsafe {
            windows_sys::Win32::Security::Cryptography::CertStrToNameW(
                0x0001_0001,
                subj_text.as_ptr(),
                3, // CERT_OID_NAME_STR
                ptr::null(),
                name_buf.as_mut_ptr(),
                &mut name_len,
                ptr::null_mut(),
            )
        };
        assert_ne!(name_ok, 0);

        let subject_blob = windows_sys::Win32::Security::Cryptography::CRYPT_INTEGER_BLOB {
            cbData: name_len,
            pbData: name_buf.as_mut_ptr(),
        };
        let ksp_wide: Vec<u16> = "Microsoft Software Key Storage Provider\0"
            .encode_utf16()
            .collect();
        let prov_info = CRYPT_KEY_PROV_INFO {
            pwszContainerName: key_name.as_ptr() as *mut u16,
            pwszProvName: ksp_wide.as_ptr() as *mut u16,
            dwProvType: 0,
            dwFlags: NCRYPT_SILENT_FLAG,
            cProvParam: 0,
            rgProvParam: ptr::null_mut(),
            dwKeySpec: CERT_NCRYPT_KEY_SPEC,
        };

        let cert_ptr = unsafe {
            CertCreateSelfSignCertificate(
                key,
                &subject_blob,
                0,
                &prov_info,
                ptr::null(),
                ptr::null(),
                ptr::null(),
                ptr::null(),
            )
        };
        assert!(!cert_ptr.is_null(), "CertCreateSelfSignCertificate failed");
        let _unused = CERT_CREATE_SELFSIGN_NO_SIGN;
        let cert = unsafe { ClientCertContext::from_owned_raw(cert_ptr) };

        let token_hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        let hostname = "SYNTH-CNG-TEST";
        let sig_b64 = sign_enrollment_pop(&cert, token_hash, hostname).expect("CNG sign PoP");

        let sig_bytes = BASE64.decode(&sig_b64).unwrap();
        assert_eq!(
            sig_bytes.len(),
            64,
            "ECDSA P-256 CNG must emit 64-byte IEEE P1363 r||s"
        );

        // Verify signature against SubjectPublicKeyInfo from the cert via p256!
        let spki_der = unsafe {
            let pki_ptr: *const windows_sys::Win32::Security::Cryptography::CERT_PUBLIC_KEY_INFO =
                &(*(*cert.ctx).pCertInfo).SubjectPublicKeyInfo;
            let mut cb: u32 = 0;
            windows_sys::Win32::Security::Cryptography::CryptEncodeObjectEx(
                0x0001_0001,
                windows_sys::Win32::Security::Cryptography::X509_PUBLIC_KEY_INFO,
                pki_ptr.cast(),
                0,
                ptr::null(),
                ptr::null_mut(),
                &mut cb,
            );
            let mut out = vec![0u8; cb as usize];
            let ok = windows_sys::Win32::Security::Cryptography::CryptEncodeObjectEx(
                0x0001_0001,
                windows_sys::Win32::Security::Cryptography::X509_PUBLIC_KEY_INFO,
                pki_ptr.cast(),
                0,
                ptr::null(),
                out.as_mut_ptr().cast(),
                &mut cb,
            );
            assert_ne!(ok, 0);
            out
        };

        let vk = VerifyingKey::from_public_key_der(&spki_der).unwrap();
        let sig = Signature::from_slice(&sig_bytes).unwrap();
        let challenge = hive_protocol::signing::build_enrollment_pop_challenge(
            token_hash,
            hostname,
            cert.thumbprint(),
        );
        vk.verify(challenge.as_bytes(), &sig)
            .expect("CNG IEEE P1363 signature verifies cleanly against SPKI");
    }
}

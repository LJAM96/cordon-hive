using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;

namespace Hive.Installer;

public sealed record AuthenticodeVerificationResult(
    bool Trusted,
    string ReasonCode,
    string? SignerThumbprint,
    string Message);

public interface IAuthenticodeTrustVerifier
{
    AuthenticodeVerificationResult Verify(string filePath, string? expectedThumbprint);
}

/// <summary>
/// Verifies Windows Authenticode signatures and certificate chains via Win32 WinVerifyTrust (wintrust.dll).
/// Fails closed when signatures are missing, untrusted, revoked, or do not match the expected thumbprint.
/// </summary>
public sealed class WindowsAuthenticodeTrustVerifier : IAuthenticodeTrustVerifier
{
    private static readonly Guid WinTrustActionGenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    private const uint WtdUiNone = 2;
    private const uint WtdRevokeWholeChain = 1;
    private const uint WtdChoiceFile = 1;
    private const uint WtdStateActionVerify = 1;
    private const uint WtdStateActionClose = 2;

    private const int ErrorSuccess = 0;
    private const int TrustENoSignature = unchecked((int)0x800B0100);
    private const int TrustESubjectFormUnknown = unchecked((int)0x800B0003);
    private const int TrustEProviderUnknown = unchecked((int)0x800B0001);
    private const int TrustEExplicitDistrust = unchecked((int)0x800B0111);
    private const int TrustEBadDigest = unchecked((int)0x80096010);
    private const int CertEExpired = unchecked((int)0x800B0101);
    private const int CertERevoked = unchecked((int)0x800B010C);

    public AuthenticodeVerificationResult Verify(string filePath, string? expectedThumbprint)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return new AuthenticodeVerificationResult(
                Trusted: false,
                ReasonCode: "authenticode_file_missing",
                SignerThumbprint: null,
                Message: "Staged file does not exist for Authenticode verification.");
        }

        var fullPath = Path.GetFullPath(filePath);
        var fileInfo = new WINTRUST_FILE_INFO
        {
            cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(),
            pcwszFilePath = fullPath,
            hFile = IntPtr.Zero,
            pgKnownSubject = IntPtr.Zero
        };

        var fileInfoPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
        var trustData = default(WINTRUST_DATA);

        try
        {
            Marshal.StructureToPtr(fileInfo, fileInfoPtr, fDeleteOld: false);

            trustData = new WINTRUST_DATA
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                pPolicyCallbackData = IntPtr.Zero,
                pSIPClientData = IntPtr.Zero,
                dwUIChoice = WtdUiNone,
                fdwRevocationChecks = WtdRevokeWholeChain,
                dwUnionChoice = WtdChoiceFile,
                pFile = fileInfoPtr,
                dwStateAction = WtdStateActionVerify,
                hWVTStateData = IntPtr.Zero,
                pwszURLReference = IntPtr.Zero,
                dwProvFlags = 0,
                dwUIContext = 0,
                pSignatureSettings = IntPtr.Zero
            };

            var status = WinVerifyTrust(IntPtr.Zero, WinTrustActionGenericVerifyV2, ref trustData);
            var signerThumbprint = TryExtractSignerThumbprint(trustData.hWVTStateData);

            if (status != ErrorSuccess)
            {
                var reasonCode = status switch
                {
                    TrustENoSignature or TrustESubjectFormUnknown or TrustEProviderUnknown => "authenticode_unsigned",
                    CertERevoked => "authenticode_cert_revoked",
                    CertEExpired => "authenticode_cert_expired",
                    TrustEExplicitDistrust => "authenticode_explicit_distrust",
                    TrustEBadDigest => "authenticode_bad_digest",
                    _ => "authenticode_untrusted"
                };

                return new AuthenticodeVerificationResult(
                    Trusted: false,
                    ReasonCode: reasonCode,
                    SignerThumbprint: signerThumbprint,
                    Message: $"Authenticode verification failed with WinTrust status 0x{status:X8} ({reasonCode}).");
            }

            if (!string.IsNullOrWhiteSpace(expectedThumbprint))
            {
                var normalizedExpected = NormalizeThumbprint(expectedThumbprint);
                var normalizedActual = NormalizeThumbprint(signerThumbprint);
                if (string.IsNullOrEmpty(normalizedActual) ||
                    !string.Equals(normalizedActual, normalizedExpected, StringComparison.OrdinalIgnoreCase))
                {
                    return new AuthenticodeVerificationResult(
                        Trusted: false,
                        ReasonCode: "authenticode_thumbprint_mismatch",
                        SignerThumbprint: signerThumbprint,
                        Message: $"Authenticode signer thumbprint '{signerThumbprint ?? "<none>"}' does not match expected '{expectedThumbprint}'.");
                }
            }

            return new AuthenticodeVerificationResult(
                Trusted: true,
                ReasonCode: "authenticode_trusted",
                SignerThumbprint: signerThumbprint,
                Message: "Authenticode signature and certificate chain verified.");
        }
        finally
        {
            if (trustData.hWVTStateData != IntPtr.Zero)
            {
                trustData.dwStateAction = WtdStateActionClose;
                _ = WinVerifyTrust(IntPtr.Zero, WinTrustActionGenericVerifyV2, ref trustData);
            }

            Marshal.DestroyStructure<WINTRUST_FILE_INFO>(fileInfoPtr);
            Marshal.FreeHGlobal(fileInfoPtr);
        }
    }

    private static string? TryExtractSignerThumbprint(IntPtr stateData)
    {
        if (stateData == IntPtr.Zero)
        {
            return null;
        }

        var provData = WTHelperProvDataFromStateData(stateData);
        if (provData == IntPtr.Zero)
        {
            return null;
        }

        var signerPtr = WTHelperGetProvSignerFromChain(provData, 0, fCounterSigner: false, 0);
        if (signerPtr == IntPtr.Zero)
        {
            return null;
        }

        var signer = Marshal.PtrToStructure<CRYPT_PROVIDER_SGNR>(signerPtr);
        if (signer.csCertChain == 0 || signer.pasCertChain == IntPtr.Zero)
        {
            return null;
        }

        var leafCert = Marshal.PtrToStructure<CRYPT_PROVIDER_CERT>(signer.pasCertChain);
        if (leafCert.pCert == IntPtr.Zero)
        {
            return null;
        }

        using var cert = new X509Certificate2(leafCert.pCert);
        return cert.Thumbprint;
    }

    private static string NormalizeThumbprint(string? thumbprint)
    {
        if (string.IsNullOrWhiteSpace(thumbprint))
        {
            return string.Empty;
        }

        return string.Concat(thumbprint.Where(static c => !char.IsWhiteSpace(c) && c != ':')).ToUpperInvariant();
    }

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false, CharSet = CharSet.Unicode)]
    private static extern int WinVerifyTrust(
        IntPtr hwnd,
        [MarshalAs(UnmanagedType.LPStruct)] Guid pgActionID,
        ref WINTRUST_DATA pWVTData);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperProvDataFromStateData(IntPtr hStateData);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperGetProvSignerFromChain(
        IntPtr pProvData,
        uint idxSigner,
        [MarshalAs(UnmanagedType.Bool)] bool fCounterSigner,
        uint idxCounterSigner);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_DATA
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CRYPT_PROVIDER_SGNR
    {
        public uint cbStruct;
        public FILETIME sftVerifyAsOf;
        public uint csCertChain;
        public IntPtr pasCertChain;
        public uint dwSignerType;
        public IntPtr psSigner;
        public uint dwError;
        public uint csCounterSigners;
        public IntPtr pasCounterSigners;
        public IntPtr pChainContext;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CRYPT_PROVIDER_CERT
    {
        public uint cbStruct;
        public IntPtr pCert;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fCommercial;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fTrustedRoot;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fSelfSigned;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fTestCert;
        public uint dwRevokedReason;
        public uint dwConfidence;
        public uint dwError;
        public IntPtr pTrustListContext;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fTrustListSignerCert;
        public IntPtr pCtlContext;
        public uint dwCtlError;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fIsCyclic;
        public IntPtr pChainElement;
    }
}

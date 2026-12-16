// KKS RT Bridge: the one DLSS runtime file the panel can fetch (Ui/DlssRuntimeDownload.cs) and the checks a file must pass
// before it is given the name Streamline loads. nvngx_dlss.dll is under NVIDIA's RTX SDKs licence and is not part of a release
// package (THIRD_PARTY.md), so it comes from NVIDIA's own repository to the player's machine, and only these exact bytes are
// accepted.
//
// Nothing here uses Unity or BepInEx: test/DlssRuntimeVerifyTest.cs compiles this file alone and runs the checks without the
// game (test/run_dlss_verify_test.ps1).
//
// The checks, in order; the first that fails is the answer:
//   1. size       the file's length is the constant's
//   2. hash       its SHA-256 is the constant's
//   3. signature  WinVerifyTrust (WINTRUST_ACTION_GENERIC_VERIFY_V2, by file, no UI) accepts its Authenticode signature
//   4. signer     the organisation of the certificate that signature was made with is "NVIDIA Corporation"
//
// Revocation: not checked (WTD_REVOKE_NONE, WTD_REVOCATION_CHECK_NONE), and the chain is built from what the machine already
// has (WTD_CACHE_ONLY_URL_RETRIEVAL). A revocation check, or fetching a missing intermediate certificate, makes Windows contact
// the certificate authority's servers; the download's rule is that one address only is contacted, and only after a click.
// What that gives up is small here: the SHA-256 pins the file to one known sequence of bytes, the signature is a second,
// independent check on top of it, and a later revocation would not change which bytes those are. A machine without the root
// certificate in its store fails check 3 and is pointed to the manual install.
//
// The signer is read from the state WinVerifyTrust itself built (WTHelperProvDataFromStateData ...), not with
// X509Certificate.CreateFromSignedFile: in this Unity's Mono that method parses the PE file with Mono's own
// AuthenticodeDeformatter, which need not pick the signature Windows verified, and behaves differently from the .NET Framework
// the stand-alone test runs on. The Win32 route is the same code under both and names the very certificate that was verified.

using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace KKSRTBridge.Ui
{
    internal static class DlssRuntimeFile
    {
        // Constants, not settings: nothing outside this file can change where the download goes or what it accepts.
        // 310.9.16 is byte for byte the nvngx_dlss.dll of the Streamline 2.14.16 release the interface headers are from.
        internal const string FileName = "nvngx_dlss.dll";
        internal const string Version = "310.9.16";
        internal const string Url = "https://raw.githubusercontent.com/NVIDIA/DLSS/v310.9.16/lib/Windows_x86_64/rel/nvngx_dlss.dll";
        internal const long Size = 58956912;
        internal const string Sha256 = "d00b5b0ab29c3ca101b70c3a5ecb3a01b7ef33766a3383a28a18623083e6123e";
        internal const string Signer = "NVIDIA Corporation";
        /// <summary>Shown to the player only; never fetched by the plugin.</summary>
        internal const string LicenseUrl = "https://github.com/NVIDIA/DLSS/blob/v310.9.16/LICENSE.txt";

        internal enum Check
        {
            Passed = 0,
            Unreadable = 1, // the file could not be opened or read
            Size = 2,
            Hash = 3,
            Signature = 4,
            Signer = 5,
        }

        /// <summary>All four checks on the file at path. Passed, or the first check that failed with what was found
        /// (detail: the size, the hash, the WinVerifyTrust result, the signer's name). Reads the whole file: call it off the
        /// main thread.</summary>
        internal static Check Verify(string path, out string detail)
        {
            detail = "";
            try
            {
                // held open without write or delete sharing while it is hashed and its signature verified: the bytes that
                // were hashed are the bytes Windows verifies
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
                {
                    if (stream.Length != Size)
                    {
                        detail = stream.Length + " bytes, " + Size + " expected";
                        return Check.Size;
                    }
                    string hash;
                    using (SHA256 sha = SHA256.Create())
                        hash = Hex(sha.ComputeHash(stream));
                    if (!string.Equals(hash, Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        detail = "SHA-256 " + hash + ", " + Sha256 + " expected";
                        return Check.Hash;
                    }
                    int trust = VerifySignature(path, out string organisation);
                    if (trust != 0)
                    {
                        detail = "WinVerifyTrust 0x" + trust.ToString("X8") + TrustName(trust);
                        return Check.Signature;
                    }
                    if (!string.Equals(organisation, Signer, StringComparison.Ordinal))
                    {
                        detail = "signed by \"" + organisation + "\", \"" + Signer + "\" expected";
                        return Check.Signer;
                    }
                }
            }
            catch (Exception e)
            {
                detail = e.GetType().Name + ": " + e.Message;
                return Check.Unreadable;
            }
            return Check.Passed;
        }

        private static string Hex(byte[] bytes)
        {
            var text = new StringBuilder(bytes.Length * 2);
            foreach (byte b in bytes)
                text.Append(b.ToString("x2"));
            return text.ToString();
        }

        private static string TrustName(int result)
        {
            switch (unchecked((uint)result))
            {
                case 0x800B0100: return " (TRUST_E_NOSIGNATURE: no signature)";
                case 0x80096010: return " (TRUST_E_BAD_DIGEST: the file does not match its signature)";
                case 0x800B0109: return " (CERT_E_UNTRUSTEDROOT: the root certificate is not trusted on this machine)";
                case 0x800B010A: return " (CERT_E_CHAINING: the certificate chain could not be built from this machine's store)";
                case 0x800B0101: return " (CERT_E_EXPIRED)";
                case 0x800B0004: return " (TRUST_E_SUBJECT_NOT_TRUSTED)";
                case 0x800B0111: return " (TRUST_E_EXPLICIT_DISTRUST)";
                default: return "";
            }
        }

        // ---- Authenticode through wintrust.dll

        [StructLayout(LayoutKind.Sequential)]
        private struct WINTRUST_FILE_INFO
        {
            public uint cbStruct;
            public IntPtr pcwszFilePath;
            public IntPtr hFile;
            public IntPtr pgKnownSubject;
        }

        [StructLayout(LayoutKind.Sequential)]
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

        private const uint WTD_UI_NONE = 2, WTD_REVOKE_NONE = 0, WTD_CHOICE_FILE = 1;
        private const uint WTD_STATEACTION_VERIFY = 1, WTD_STATEACTION_CLOSE = 2;
        private const uint WTD_REVOCATION_CHECK_NONE = 0x10, WTD_CACHE_ONLY_URL_RETRIEVAL = 0x1000;
        private const uint CERT_NAME_ATTR_TYPE = 3;
        private const string OidOrganisation = "2.5.4.10";

        [DllImport("wintrust.dll", ExactSpelling = true, PreserveSig = true)]
        private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid action, ref WINTRUST_DATA data);

        [DllImport("wintrust.dll", ExactSpelling = true)]
        private static extern IntPtr WTHelperProvDataFromStateData(IntPtr stateData);

        [DllImport("wintrust.dll", ExactSpelling = true)]
        private static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr provData, uint signerIndex, int counterSigner, uint counterSignerIndex);

        [DllImport("wintrust.dll", ExactSpelling = true)]
        private static extern IntPtr WTHelperGetProvCertFromChain(IntPtr signer, uint certIndex);

        [DllImport("crypt32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern uint CertGetNameStringW(IntPtr certContext, uint type, uint flags, [MarshalAs(UnmanagedType.LPStr)] string typePara,
                                                      StringBuilder name, uint capacity);

        // WinVerifyTrust's result (0: the signature is valid and chains to a root this machine trusts) and, when it is 0, the
        // organisation (O=) of the certificate the verified signature was made with
        private static int VerifySignature(string path, out string organisation)
        {
            organisation = "";
            var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE"); // WINTRUST_ACTION_GENERIC_VERIFY_V2
            IntPtr pathPtr = Marshal.StringToHGlobalUni(path);
            IntPtr filePtr = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(WINTRUST_FILE_INFO)));
            var data = new WINTRUST_DATA
            {
                cbStruct = (uint)Marshal.SizeOf(typeof(WINTRUST_DATA)),
                dwUIChoice = WTD_UI_NONE,
                fdwRevocationChecks = WTD_REVOKE_NONE,
                dwUnionChoice = WTD_CHOICE_FILE,
                pFile = filePtr,
                dwStateAction = WTD_STATEACTION_VERIFY,
                // no network (see the top of the file)
                dwProvFlags = WTD_REVOCATION_CHECK_NONE | WTD_CACHE_ONLY_URL_RETRIEVAL,
            };
            try
            {
                Marshal.StructureToPtr(new WINTRUST_FILE_INFO
                {
                    cbStruct = (uint)Marshal.SizeOf(typeof(WINTRUST_FILE_INFO)),
                    pcwszFilePath = pathPtr,
                }, filePtr, false);
                int result = WinVerifyTrust(new IntPtr(-1) /* INVALID_HANDLE_VALUE: no window */, ref action, ref data);
                if (result == 0)
                {
                    IntPtr prov = data.hWVTStateData != IntPtr.Zero ? WTHelperProvDataFromStateData(data.hWVTStateData) : IntPtr.Zero;
                    IntPtr signer = prov != IntPtr.Zero ? WTHelperGetProvSignerFromChain(prov, 0, 0, 0) : IntPtr.Zero;
                    IntPtr cert = signer != IntPtr.Zero ? WTHelperGetProvCertFromChain(signer, 0) : IntPtr.Zero;
                    // CRYPT_PROVIDER_CERT { DWORD cbStruct; PCCERT_CONTEXT pCert; ... }: the pointer follows the DWORD, aligned
                    IntPtr context = cert != IntPtr.Zero ? Marshal.ReadIntPtr(cert, IntPtr.Size) : IntPtr.Zero;
                    if (context != IntPtr.Zero)
                    {
                        var name = new StringBuilder(512);
                        if (CertGetNameStringW(context, CERT_NAME_ATTR_TYPE, 0, OidOrganisation, name, (uint)name.Capacity) > 1)
                            organisation = name.ToString();
                    }
                }
                return result;
            }
            finally
            {
                data.dwStateAction = WTD_STATEACTION_CLOSE;
                WinVerifyTrust(new IntPtr(-1), ref action, ref data);
                Marshal.FreeHGlobal(filePtr);
                Marshal.FreeHGlobal(pathPtr);
            }
        }
    }
}

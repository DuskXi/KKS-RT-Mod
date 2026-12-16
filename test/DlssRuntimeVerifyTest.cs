// KKS RT Bridge: the checks a downloaded nvngx_dlss.dll must pass (managed/Ui/DlssRuntimeFile.cs, the same file the plugin
// builds: size, SHA-256, Authenticode signature, signer) on three inputs, without the game:
//   genuine   the nvngx_dlss.dll of the Streamline 2.14.16 release                -> Passed
//   other     another NVIDIA-signed nvngx_dlss.dll (the release's development one) -> refused (Size or Hash)
//   tampered  a copy of the genuine file with one byte changed, made in the system's temporary folder and deleted
//             afterwards                                                           -> refused (Hash)
// Build and run (no Unity, no game): test\run_dlss_verify_test.ps1, or by hand
//   csc /nologo /out:obj\DlssRuntimeVerifyTest.exe managed\Ui\DlssRuntimeFile.cs test\DlssRuntimeVerifyTest.cs
//   obj\DlssRuntimeVerifyTest.exe <genuine nvngx_dlss.dll> <another NVIDIA-signed nvngx_dlss.dll>
// Exit code 0: every input answered as expected; 1: one did not; 2: an input file is missing.

using System;
using System.IO;
using KKSRTBridge.Ui;

namespace KKSRTBridge
{
    internal static class DlssRuntimeVerifyTest
    {
        private static int _failed;

        private static void Case(string name, string path, params DlssRuntimeFile.Check[] expected)
        {
            DlssRuntimeFile.Check got = DlssRuntimeFile.Verify(path, out string detail);
            bool ok = Array.IndexOf(expected, got) >= 0;
            if (!ok)
                _failed++;
            Console.WriteLine((ok ? "ok    " : "FAIL  ") + name + ": " + got + (detail.Length > 0 ? " (" + detail + ")" : "") +
                              (ok ? "" : "; expected " + string.Join(" or ", Array.ConvertAll(expected, e => e.ToString()))));
            Console.WriteLine("      " + path + ", " + new FileInfo(path).Length + " bytes");
        }

        private static int Main(string[] args)
        {
            if (args.Length != 2 || !File.Exists(args[0]) || !File.Exists(args[1]))
            {
                Console.WriteLine("usage: DlssRuntimeVerifyTest <genuine nvngx_dlss.dll " + DlssRuntimeFile.Version +
                                  "> <another NVIDIA-signed nvngx_dlss.dll>");
                return 2;
            }
            Console.WriteLine("expected: " + DlssRuntimeFile.Size + " bytes, SHA-256 " + DlssRuntimeFile.Sha256 + ", signed by \"" +
                              DlssRuntimeFile.Signer + "\"");
            Case("genuine", args[0], DlssRuntimeFile.Check.Passed);
            Case("other version", args[1], DlssRuntimeFile.Check.Size, DlssRuntimeFile.Check.Hash);
            string copy = Path.Combine(Path.GetTempPath(), "kksrt_dlss_verify_" + Guid.NewGuid().ToString("N") + ".dll");
            try
            {
                byte[] bytes = File.ReadAllBytes(args[0]);
                int at = bytes.Length / 2;
                bytes[at] ^= 0x01;
                File.WriteAllBytes(copy, bytes);
                Console.WriteLine("      (tampered: byte " + at + " of the genuine file flipped in its lowest bit)");
                Case("tampered", copy, DlssRuntimeFile.Check.Hash);
            }
            finally
            {
                if (File.Exists(copy))
                    File.Delete(copy);
            }
            Console.WriteLine(_failed == 0 ? "all 3 as expected" : _failed + " NOT as expected");
            return _failed == 0 ? 0 : 1;
        }
    }
}

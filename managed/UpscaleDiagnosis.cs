// KKS RT Bridge, 2026-12-12 (a test copy had neither FSR nor DLSS because their DLLs had not come along with the
// plugin, and a bare failure tells a player nothing of its cause - the interface must give the
// reason it found, not only "failed"): super resolution's self-check at the start (the vendors' DLLs beside the bridge, their
// versions) and, for a backend that cannot run, why and what to do about it, in the player's words. The native side keeps the
// kind, the error code and the log's own line (RTB_UpscaleReason, native/Upscale.h: UpscaleWhyKind).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using BepInEx.Logging;
using UnityEngine;

namespace KKSRTBridge
{
    internal static class UpscaleDiagnosis
    {
        private sealed class VendorFile
        {
            internal string Name;
            internal bool Dlss;         // else FSR
            internal int[] Version;     // what the bridge was built and tested against
            internal bool Missing;
            internal bool MissingAtStart; // what the process started with: Streamline is loaded at the bridge's start only
            internal string Found;      // another version than that (null: the right one, or missing)
        }

        // the versions build.ps1 puts beside the bridge (section 3c): AMD FidelityFX SDK 2.3.0, NVIDIA Streamline 2.14.16
        private static readonly VendorFile[] Files =
        {
            new VendorFile { Name = "amd_fidelityfx_loader_dx12.dll", Version = new[] { 2, 3, 0 } },
            new VendorFile { Name = "amd_fidelityfx_upscaler_dx12.dll", Version = new[] { 4, 1, 1 } },
            new VendorFile { Name = "sl.interposer.dll", Dlss = true, Version = new[] { 2, 14, 16 } },
            new VendorFile { Name = "sl.common.dll", Dlss = true, Version = new[] { 2, 14, 16 } },
            new VendorFile { Name = "sl.dlss.dll", Dlss = true, Version = new[] { 2, 14, 16 } },
            new VendorFile { Name = "nvngx_dlss.dll", Dlss = true, Version = new[] { 310, 9, 16 } },
        };

        private const string FsrFrom = "AMD FidelityFX SDK 2.3.0", DlssFrom = "NVIDIA Streamline SDK 2.14.16";

        private static string _dir = "";
        private static bool _checked;

        private static bool Nvidia => SystemInfo.graphicsDeviceVendorID == 0x10DE;

        /// <summary>At the plugin's start: every vendor DLL looked for and its version read; what is wrong said once in the log.</summary>
        internal static void Check(string pluginDir, ManualLogSource log)
        {
            _dir = pluginDir ?? "";
            _log = log;
            foreach (VendorFile f in Files)
            {
                Look(f);
                f.MissingAtStart = f.Missing;
            }
            _checked = true;
            _notice = NoticeText();
            Ui.DlssRuntimeDownload.Init(log);
            string fsr = FilesText(false), dlss = FilesText(true);
            if (fsr == null && dlss == null)
                log.LogInfo("Super resolution self-check: all " + Files.Length + " vendor DLLs beside the bridge, the versions as expected");
            if (fsr != null)
                log.LogWarning("超分自检：FSR：" + fsr);
            if (dlss != null)
                log.LogWarning("超分自检：DLSS：" + dlss);
        }

        private static ManualLogSource _log;

        private static void Look(VendorFile f)
        {
            string path = Path.Combine(_dir, f.Name);
            f.Missing = !File.Exists(path);
            f.Found = null;
            if (f.Missing)
                return;
            try
            {
                FileVersionInfo v = FileVersionInfo.GetVersionInfo(path);
                if (v.FileMajorPart != f.Version[0] || v.FileMinorPart != f.Version[1] || v.FileBuildPart != f.Version[2])
                    f.Found = v.FileMajorPart + "." + v.FileMinorPart + "." + v.FileBuildPart;
            }
            catch (Exception e)
            {
                f.Found = "?";
                _log?.LogWarning("Super resolution self-check: the version of " + f.Name + " could not be read: " + e.Message);
            }
        }

        /// <summary>The folder of the native DLL and the vendors' DLLs (the plugin's own, as Check was given it).</summary>
        internal static string Dir => _dir;

        /// <summary>The card the game draws with is NVIDIA's (DLSS runs on no other).</summary>
        internal static bool GpuIsNvidia => Nvidia;

        /// <summary>A vendor DLL (by its file name) is not beside the bridge, as last looked (Check, Rescan).</summary>
        internal static bool Missing(string name)
        {
            foreach (VendorFile f in Files)
                if (string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase))
                    return f.Missing;
            return false;
        }

        /// <summary>The Streamline DLLs (sl.*.dll, part of a release package) that are not beside the bridge; empty: none.</summary>
        internal static string[] MissingStreamline()
        {
            var missing = new List<string>();
            foreach (VendorFile f in Files)
                if (f.Dlss && f.Missing && f.Name != Ui.DlssRuntimeFile.FileName)
                    missing.Add(f.Name);
            return missing.ToArray();
        }

        /// <summary>Looked again (the panel while it shows the DLSS runtime's state, and after a download): a file put there
        /// since the start is seen; one that appeared has its version read. Main thread.</summary>
        internal static void Rescan()
        {
            if (!_checked)
                return;
            bool changed = false;
            foreach (VendorFile f in Files)
            {
                bool missing = !File.Exists(Path.Combine(_dir, f.Name));
                if (missing == f.Missing)
                    continue;
                changed = true;
                Look(f);
            }
            if (changed)
                _notice = NoticeText();
        }

        // DLSS's files were not all there when the process started and are now: Streamline is loaded at the bridge's start
        // only, so DLSS runs after the game is started again
        private static bool DlssAfterRestart()
        {
            bool lacked = false;
            foreach (VendorFile f in Files)
            {
                if (!f.Dlss)
                    continue;
                if (f.Missing)
                    return false;
                lacked |= f.MissingAtStart;
            }
            return lacked;
        }

        private static bool AnyMissing(bool dlss)
        {
            foreach (VendorFile f in Files)
                if (f.Dlss == dlss && f.Missing)
                    return true;
            return false;
        }

        // what the self-check found wrong with a backend's files, and what to do (null: nothing)
        private static string FilesText(bool dlss)
        {
            if (!_checked)
                return null;
            var missing = new List<string>();
            var other = new List<string>();
            foreach (VendorFile f in Files)
            {
                if (f.Dlss != dlss)
                    continue;
                if (f.Missing)
                    missing.Add(f.Name);
                else if (f.Found != null)
                    other.Add(f.Name + "（现在 " + f.Found + "，应为 " + f.Version[0] + "." + f.Version[1] + "." + f.Version[2] + "）");
            }
            string from = dlss ? DlssFrom : FsrFrom;
            if (missing.Count > 0)
            {
                // FSR's two and Streamline's three are part of a release package; nvngx_dlss.dll is NVIDIA's own and is not
                // (THIRD_PARTY.md): the panel fetches it from NVIDIA on a click (Ui/DlssRuntimeDownload.cs)
                bool runtime = missing.Remove(Ui.DlssRuntimeFile.FileName);
                string runtimeText = "缺少 DLSS 运行库 " + Ui.DlssRuntimeFile.FileName + "（NVIDIA 的文件，不随发行包提供）。在设置面板（F7）“性能”页的超分辨率一节点“" +
                                     Ui.DlssRuntimeDownload.DownloadLabel + "”，或手动放进 " + _dir + "（文件来自 " + DlssFrom +
                                     "，说明见 " + Ui.DlssRuntimeDownload.ManualDoc + "），然后重启游戏";
                if (missing.Count == 0)
                    return runtimeText;
                return "缺少文件 " + string.Join("、", missing.ToArray()) + "。这些文件随发行包提供：请重新安装发行包（把压缩包里的文件全部解压到 " + _dir +
                       "；文件来自 " + from + "），然后重启游戏" + (runtime ? "。另外，" + runtimeText : "");
            }
            if (other.Count > 0)
                return "文件版本不对：" + string.Join("、", other.ToArray()) + "。请换成 " + from + " 里的文件，然后重启游戏";
            return null;
        }

        /// <summary>The panel's line at the top: files missing or of another version. NVIDIA's only on an NVIDIA card (no one else
        /// can use them); null when all is well.</summary>
        private static string _notice; // worked out once, in Check (the interface asks on every event)

        /// <summary>The top of every tab: why what was chosen does not run (problem, SuperResolution.Problem) when there is such a
        /// thing - it names missing files itself - else the self-check's line.</summary>
        internal static string Top(string problem)
        {
            string top = string.IsNullOrEmpty(problem) ? _notice : "超分辨率：" + problem;
            // the DLSS runtime's download (progress, result), for the web page too: it shows this text and starts nothing
            string download = Ui.DlssRuntimeDownload.StatusLine();
            if (download == null)
                return top;
            return string.IsNullOrEmpty(top) ? download : top + "\n" + download;
        }

        private static string NoticeText()
        {
            string fsr = FilesText(false), dlss = Nvidia ? FilesText(true) : null;
            if (fsr == null && dlss == null)
                return null;
            return (fsr != null ? "FSR 超分：" + fsr : "") + (fsr != null && dlss != null ? "\n" : "") + (dlss != null ? "DLSS 超分：" + dlss : "");
        }

        private static readonly StringBuilder Buffer = new StringBuilder(1024);
        private static readonly int[] Versions = new int[12];
        private static readonly string[] SlResults =
        {
            "eOk", "eErrorIO", "eErrorDriverOutOfDate", "eErrorOSOutOfDate", "eErrorOSDisabledHWS", "eErrorDeviceNotCreated",
            "eErrorNoSupportedAdapterFound", "eErrorAdapterNotSupported", "eErrorNoPlugins", "eErrorVulkanAPI", "eErrorDXGIAPI", "eErrorD3DAPI",
            "eErrorNRDAPI", "eErrorNVAPI", "eErrorReflexAPI", "eErrorNGXFailed", "eErrorJSONParsing", "eErrorMissingProxy",
            "eErrorMissingResourceState", "eErrorInvalidIntegration", "eErrorMissingInputParameter", "eErrorNotInitialized", "eErrorComputeFailed",
            "eErrorInitNotCalled", "eErrorExceptionHandler", "eErrorInvalidParameter", "eErrorMissingConstants", "eErrorDuplicatedConstants",
            "eErrorMissingOrInvalidAPI", "eErrorCommonConstantsMissing", "eErrorUnsupportedInterface", "eErrorFeatureMissing",
            "eErrorFeatureNotSupported", "eErrorFeatureMissingHooks", "eErrorFeatureFailedToLoad", "eErrorFeatureWrongPriority",
            "eErrorFeatureMissingDependency", "eErrorFeatureManagerInvalidState", "eErrorInvalidState", "eWarnOutOfVRAM",
        };

        // native UpscaleWhyKind
        private const int MissingFile = 1, NotLoaded = 2, EntryPoints = 3, SwitchedOff = 4, InitFailed = 5, Gpu = 6, DeviceLost = 7, Size = 8, Evaluate = 9, Studio = 10;

        /// <summary>Why a backend cannot run and what to do, for the interface. The native reason first when there is one (what really
        /// happened), else the files the self-check missed; never empty.</summary>
        internal static string Reason(UpscalerChoice backend, string insteadText)
        {
            bool dlss = backend == UpscalerChoice.Dlss;
            string name = dlss ? "DLSS" : "FSR";
            string instead = string.IsNullOrEmpty(insteadText) ? "" : "。现在改用" + insteadText;
            Buffer.Length = 0;
            int kind = Native.RTB_UpscaleReason(dlss ? 2 : 1, out int error, Versions, Versions.Length, Buffer, Buffer.Capacity);
            string line = Buffer.Length > 0 ? "（日志：" + Buffer + "）" : "";
            string code = dlss && error >= 0 && error < SlResults.Length ? error + " " + SlResults[error] : error.ToString();
            string files = FilesText(dlss);
            // the environment variable and the studio's pause first: they hold whatever else is true
            if (dlss && kind != SwitchedOff && kind != Studio)
            {
                // not an NVIDIA card: no file put beside the bridge changes that, so the files are not what is asked for
                if (!Nvidia && kind != Gpu)
                    return "这台电脑的显卡（" + SystemInfo.graphicsDeviceName + "）不是 NVIDIA 显卡，DLSS 只能在 NVIDIA RTX 显卡上运行。FSR 不限显卡品牌" + instead;
                // the files were completed after the start (the panel's download, or by hand)
                if (DlssAfterRestart())
                    return "DLSS 的文件已经齐了，但 DLSS 只在游戏启动时加载：重启游戏后 DLSS 可用" + instead;
                // a DLL missing: Streamline reports that in its own terms (a failed start, a feature not supported on this
                // card), which would send the player to the driver; the missing file is the cause
                if (files != null && AnyMissing(true))
                    return files + instead + line;
            }
            switch (kind)
            {
                case SwitchedOff:
                    return "DLSS 被环境变量 KKSRT_STREAMLINE=0 关掉了。要用 DLSS，请删掉这个环境变量再重启游戏" + instead + (files != null ? "。另外，" + files : "");
                case Studio:
                    return "Studio 里 DLSS 暂停：换场景后有一次未查清的显卡挂死" + (instead.Length > 0 ? "，改用" + insteadText : "") +
                           "。查清修好后，新版本会自动恢复 DLSS，不用改设置；主游戏里 DLSS 照常能用" + (files != null ? "。另外，" + files : "");
                case MissingFile:
                    return (files ?? name + " 的文件不在 " + _dir + " 里，请补上后重启游戏" + line) + instead;
                case NotLoaded:
                    return name + " 的文件在，但 Windows 没能载入它，错误码 " + error + "：文件可能损坏，或被杀毒软件拦住。请重新拷一份到 " + _dir +
                           "，并检查杀毒软件的隔离区，然后重启游戏" + instead + line;
                case EntryPoints:
                    return name + " 的文件版本和本 mod 不配套。请换成 " + (dlss ? DlssFrom : FsrFrom) + " 里的文件，然后重启游戏" + instead + line;
                case Gpu:
                    return GpuText(error) + instead + line;
                case InitFailed:
                    return name + " 初始化失败，错误码 " + code + "。请重启游戏再试；还不行就更新显卡驱动，并把日志一起反馈" + instead + line;
                case DeviceLost:
                    return "显卡设备重置过，" + name + " 要重启游戏才能再用" + instead + line;
                case Size:
                    return name + " 不接受现在的分辨率或档位，错误码 " + code + "。请换一个超分档位，或换一个游戏分辨率" + instead + line;
                case Evaluate:
                    return name + " 处理画面时出错，错误码 " + code + "。请换一个超分档位，或点上面的“重启光追”" + instead + line;
                default:
                    return (files ?? name + " 现在不能运行，程序没有记录到原因；请把日志里带 super resolution 的几行反馈给作者") + instead;
            }
        }

        // the card, its driver or Windows: what was found and the least that is asked for (as Streamline gives them)
        private static string GpuText(int error)
        {
            string card = SystemInfo.graphicsDeviceName;
            string driver = Version(0, 2), driverNeeded = Version(3, 2), os = Version(6, 3), osNeeded = Version(9, 3);
            string result = error >= 0 && error < SlResults.Length ? SlResults[error] : "";
            if (result == "eErrorDriverOutOfDate")
                return "显卡驱动太旧" + (driver != null ? "（现在 " + driver + "）" : "") + "，DLSS 至少要 " + (driverNeeded ?? "更新的版本") +
                       "。请到 NVIDIA 官网更新驱动，然后重启电脑";
            if (result == "eErrorOSOutOfDate")
                return "Windows 版本太旧" + (os != null ? "（现在 " + os + "）" : "") + "，DLSS 至少要 " + (osNeeded ?? "更新的版本") + "。请更新 Windows";
            if (result == "eErrorOSDisabledHWS")
                return "Windows 的“硬件加速 GPU 计划”没有打开。请在 设置 → 系统 → 屏幕 → 显示卡 里打开它，然后重启电脑";
            return "这张显卡（" + card + "）不支持 DLSS：DLSS 需要 NVIDIA RTX 20 系或更新的显卡" + (driverNeeded != null ? "，驱动至少 " + driverNeeded : "") +
                   "。请改选 FSR，它不限显卡品牌";
        }

        private static string Version(int at, int parts)
        {
            if (Versions[at] == 0)
                return null;
            string text = Versions[at].ToString();
            for (int i = 1; i < parts; i++)
                text += "." + (parts == 2 ? Versions[at + i].ToString("00") : Versions[at + i].ToString());
            return text;
        }
    }
}

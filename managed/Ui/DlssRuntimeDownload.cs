// KKS RT Bridge: the DLSS runtime (nvngx_dlss.dll) fetched from NVIDIA on the player's click, in the settings panel's super
// resolution card. The file is under NVIDIA's RTX SDKs licence and is not part of a release package (THIRD_PARTY.md); FSR's
// two DLLs and Streamline's three are. So a release has FSR as it comes, and DLSS once this one file is beside the bridge.
//
// The network is used in one place only, Run() below, and Run() is started in one place only: the click on 同意并下载, which
// is drawn only after the click on the download button has shown NVIDIA's terms. Nothing is fetched at the start, nothing
// checks for updates, no other address is contacted, and there is no setting, environment variable, web call or bot command
// that starts it: a render bot or an instance, where nobody clicks, never downloads. The web page shows the state (through
// UpscaleDiagnosis.Top) and has no call that starts a download, since any program on the machine can call the web interface.
//
// The download: UnityWebRequest with DownloadHandlerFile, so the bytes go to the disk as they arrive and the main thread only
// polls. Unity's own TLS stack carries it; Mono's HttpWebRequest in this Unity version negotiates TLS 1.2 unreliably. No
// redirect is followed (redirectLimit 0): the constant's host answers itself or the download fails. It is written to
// nvngx_dlss.dll.download, checked there on a worker thread (Ui/DlssRuntimeFile.cs: size, SHA-256, Authenticode signature,
// signer), and only a file that passed all four is renamed to nvngx_dlss.dll. An existing nvngx_dlss.dll is never replaced.
// Streamline is loaded at the bridge's start only, so DLSS runs after the game is started again; nothing is loaded here.
//
// Every failure says its cause and what the player can do next, and always offers the folder and the manual install.

using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.Networking;

namespace KKSRTBridge.Ui
{
    internal static class DlssRuntimeDownload
    {
        internal const string DownloadLabel = "从 NVIDIA 下载 DLSS 运行库";
        internal const string ManualDoc = "docs/上手/超分运行库.md";

        private const int TotalTimeoutSeconds = 1800; // the whole request (59 MB on a slow line)
        private const float StallSeconds = 60f;       // no new byte for this long
        private const string TempSuffix = ".download";

        private enum Stage
        {
            Idle,        // the file's state, the buttons
            Confirm,     // NVIDIA's terms shown; nothing requested yet
            Downloading,
            Verifying,
            Done,
            Failed,
        }

        private static ManualLogSource _log;
        private static Stage _stage = Stage.Idle;
        private static string _failure = "";       // the cause and what to do
        private static long _received;
        private static bool _cancel;
        private static Runner _runner;
        private static UnityWebRequest _request;   // the running one (aborted when the game quits)
        private static string _tempPath;

        // what one IMGUI event draws must not change between its layout and its repaint: read at each layout
        private static Stage _shown = Stage.Idle;
        private static bool _shownRuntimeMissing;
        private static string[] _shownStreamlineMissing = new string[0];
        private static float _nextScan;
        private static float _copiedUntil;
        private static string _folderNote = "", _shownFolderNote = ""; // the folder would not open: why
        private static Texture2D _barBack, _barFill;

        internal static void Init(ManualLogSource log)
        {
            _log = log;
        }

        private static string Megabytes(long bytes) => (bytes / 1e6).ToString("0.0");

        /// <summary>One line for the top of the panel and the web page while there is something to say (a download running,
        /// its result); null otherwise.</summary>
        internal static string StatusLine()
        {
            switch (_stage)
            {
                case Stage.Downloading:
                    return "DLSS 运行库：正在下载 " + Megabytes(_received) + " / " + Megabytes(DlssRuntimeFile.Size) + " MB（" +
                           Mathf.FloorToInt(100f * Fraction()) + "%）";
                case Stage.Verifying:
                    return "DLSS 运行库：正在校验";
                case Stage.Done:
                    return "DLSS 运行库已下载并通过校验：重启游戏后 DLSS 可用";
                case Stage.Failed:
                    return "DLSS 运行库下载没有成功：" + _failure;
                default:
                    return null;
            }
        }

        private static float Fraction() => Mathf.Clamp01(_received / (float)DlssRuntimeFile.Size);

        // ---- the panel's super resolution card (ControlPanel.FeatureExtras): the whole flow is drawn here

        internal static void Draw(float width)
        {
            if (Event.current.type == EventType.Layout)
            {
                if (Time.unscaledTime >= _nextScan && _stage != Stage.Downloading && _stage != Stage.Verifying)
                {
                    _nextScan = Time.unscaledTime + 2f;
                    UpscaleDiagnosis.Rescan(); // a file put there by hand since
                }
                _shown = _stage;
                _shownRuntimeMissing = UpscaleDiagnosis.Missing(DlssRuntimeFile.FileName);
                _shownStreamlineMissing = UpscaleDiagnosis.MissingStreamline();
                _shownFolderNote = _folderNote;
            }
            ControlPanel.Styles.Ensure();
            GUILayoutOption wide = GUILayout.Width(Mathf.Max(120f, width));
            if (_shownFolderNote.Length > 0)
                GUILayout.Label(_shownFolderNote, ControlPanel.Styles.Warn, wide);
            switch (_shown)
            {
                case Stage.Idle:
                    // DLSS runs on NVIDIA cards only: nothing to offer on another
                    if (!UpscaleDiagnosis.GpuIsNvidia || (_shownStreamlineMissing.Length == 0 && !_shownRuntimeMissing))
                        return;
                    GUILayout.Space(8f);
                    if (_shownStreamlineMissing.Length > 0)
                    {
                        // Streamline's DLLs are part of the release package: not fetched here
                        GUILayout.Label("DLSS 不可用：缺少 " + string.Join("、", _shownStreamlineMissing) +
                                        "。这些文件随发行包提供，请重新安装发行包（把压缩包里的文件全部解压到插件文件夹），然后重启游戏。" +
                                        (_shownRuntimeMissing ? "装好后这里可以下载 DLSS 运行库 " + DlssRuntimeFile.FileName + "。" : "") +
                                        "选了 DLSS 时由 FSR 代替。", ControlPanel.Styles.Warn, wide);
                        GUILayout.BeginHorizontal();
                        FolderButton();
                        GUILayout.FlexibleSpace();
                        GUILayout.EndHorizontal();
                        return;
                    }
                    GUILayout.Label("DLSS 不可用：没有 DLSS 运行库 " + DlssRuntimeFile.FileName + "（NVIDIA 的文件，不随发行包提供）。选了 DLSS 时由 FSR 代替。",
                                    ControlPanel.Styles.Warn, wide);
                    GUILayout.BeginHorizontal();
                    if (GUILayout.Button(DownloadLabel, ControlPanel.Styles.Button, GUILayout.Width(220f), GUILayout.Height(28f)))
                        _stage = Stage.Confirm; // the terms first; no request yet
                    FolderButton();
                    GUILayout.FlexibleSpace();
                    GUILayout.EndHorizontal();
                    ManualLine(wide);
                    return;
                case Stage.Confirm:
                    GUILayout.Space(8f);
                    GUILayout.Label("下载 DLSS 运行库之前请先看清：", ControlPanel.Styles.FeatureName, wide);
                    GUILayout.Label("· " + DlssRuntimeFile.FileName + "（版本 " + DlssRuntimeFile.Version + "，约 " + Megabytes(DlssRuntimeFile.Size) +
                                    " MB）是 NVIDIA 的 DLSS 运行库，由 NVIDIA 按它自己的许可提供，不属于本 mod。\n" +
                                    "· 文件从 NVIDIA 的 GitHub 仓库（github.com/NVIDIA/DLSS）直接下载到本机的插件文件夹，只访问这一个地址。\n" +
                                    "· 使用这个文件即表示你接受 NVIDIA 的许可，许可全文在：\n  " + DlssRuntimeFile.LicenseUrl + "\n" +
                                    "· 下载后会核对大小、SHA-256、数字签名和签名者（NVIDIA Corporation），全部通过才安装；装好后要重启游戏。",
                                    ControlPanel.Styles.Tip, wide);
                    GUILayout.BeginHorizontal();
                    if (GUILayout.Button(new GUIContent("打开许可页面", "用系统浏览器打开 NVIDIA 的许可全文"), ControlPanel.Styles.Button, GUILayout.Width(120f), GUILayout.Height(26f)))
                        Application.OpenURL(DlssRuntimeFile.LicenseUrl);
                    if (GUILayout.Button(Time.unscaledTime < _copiedUntil ? "已复制" : "复制许可地址", ControlPanel.Styles.Button, GUILayout.Width(120f), GUILayout.Height(26f)))
                    {
                        GUIUtility.systemCopyBuffer = DlssRuntimeFile.LicenseUrl;
                        _copiedUntil = Time.unscaledTime + 2f;
                    }
                    GUILayout.FlexibleSpace();
                    GUILayout.EndHorizontal();
                    GUILayout.Space(4f);
                    GUILayout.BeginHorizontal();
                    // the only place a download starts
                    if (GUILayout.Button("同意并下载", ControlPanel.Styles.Button, GUILayout.Width(120f), GUILayout.Height(28f)))
                        Start();
                    if (GUILayout.Button("取消", ControlPanel.Styles.Button, GUILayout.Width(80f), GUILayout.Height(28f)))
                        _stage = Stage.Idle;
                    GUILayout.FlexibleSpace();
                    GUILayout.EndHorizontal();
                    return;
                case Stage.Downloading:
                    GUILayout.Space(8f);
                    GUILayout.Label("正在从 NVIDIA 下载 DLSS 运行库", ControlPanel.Styles.SettingName, wide);
                    Bar(width, Fraction());
                    GUILayout.BeginHorizontal();
                    GUILayout.Label("已下载 " + Megabytes(_received) + " / " + Megabytes(DlssRuntimeFile.Size) + " MB，" +
                                    Mathf.FloorToInt(100f * Fraction()) + "%", ControlPanel.Styles.Tip);
                    GUILayout.FlexibleSpace();
                    if (GUILayout.Button("取消", ControlPanel.Styles.Button, GUILayout.Width(80f), GUILayout.Height(26f)))
                        _cancel = true;
                    GUILayout.EndHorizontal();
                    return;
                case Stage.Verifying:
                    GUILayout.Space(8f);
                    GUILayout.Label("正在校验", ControlPanel.Styles.SettingName, wide);
                    Bar(width, 1f);
                    GUILayout.Label("已下载 " + Megabytes(DlssRuntimeFile.Size) + " / " + Megabytes(DlssRuntimeFile.Size) +
                                    " MB，100%。正在核对大小、SHA-256、数字签名和签名者，通过后才安装", ControlPanel.Styles.Tip, wide);
                    return;
                case Stage.Done:
                    GUILayout.Space(8f);
                    GUILayout.Label("DLSS 运行库已下载并通过校验（" + DlssRuntimeFile.FileName + " " + DlssRuntimeFile.Version +
                                    "）。DLSS 只在游戏启动时加载：重启游戏后 DLSS 可用。", ControlPanel.Styles.FeatureName, wide);
                    GUILayout.BeginHorizontal();
                    FolderButton();
                    GUILayout.FlexibleSpace();
                    GUILayout.EndHorizontal();
                    return;
                case Stage.Failed:
                    GUILayout.Space(8f);
                    GUILayout.Label("DLSS 运行库下载没有成功：" + _failure, ControlPanel.Styles.Warn, wide);
                    GUILayout.BeginHorizontal();
                    // back to the file's state: downloading again goes through the terms again
                    if (GUILayout.Button("重试", ControlPanel.Styles.Button, GUILayout.Width(80f), GUILayout.Height(28f)))
                    {
                        UpscaleDiagnosis.Rescan();
                        _stage = Stage.Idle;
                    }
                    FolderButton();
                    GUILayout.FlexibleSpace();
                    GUILayout.EndHorizontal();
                    ManualLine(wide);
                    return;
            }
        }

        private static void ManualLine(GUILayoutOption wide)
        {
            GUILayout.Label("也可以手动安装：从 NVIDIA Streamline SDK 2.14.16 发行包的 bin\\x64\\ 取 " + DlssRuntimeFile.FileName +
                            "，放进插件文件夹（点“打开文件夹”），然后重启游戏。说明见 " + ManualDoc, ControlPanel.Styles.Tip, wide);
        }

        private static void FolderButton()
        {
            if (!GUILayout.Button(new GUIContent("打开文件夹", UpscaleDiagnosis.Dir), ControlPanel.Styles.Button, GUILayout.Width(100f), GUILayout.Height(28f)))
                return;
            try
            {
                Process.Start("explorer.exe", "\"" + UpscaleDiagnosis.Dir + "\"");
                _folderNote = "";
            }
            catch (Exception e)
            {
                _folderNote = "打不开文件夹（" + e.GetType().Name + "：" + e.Message + "）。请在资源管理器里手动打开：" + UpscaleDiagnosis.Dir;
                _log?.LogWarning("DLSS runtime download: the folder could not be opened: " + e.Message);
            }
        }

        // a filled bar: the track, and the part done over it
        private static void Bar(float width, float fraction)
        {
            if (_barBack == null)
            {
                _barBack = Flat(new Color(0.58f, 0.64f, 0.84f, 0.30f));
                _barFill = Flat(new Color(0.22f, 0.74f, 0.97f, 1f));
            }
            Rect r = GUILayoutUtility.GetRect(Mathf.Max(120f, width), 12f, GUILayout.Width(Mathf.Max(120f, width)), GUILayout.Height(12f));
            if (Event.current.type != EventType.Repaint)
                return;
            GUI.DrawTexture(r, _barBack);
            GUI.DrawTexture(new Rect(r.x, r.y, r.width * Mathf.Clamp01(fraction), r.height), _barFill);
        }

        private static Texture2D Flat(Color colour)
        {
            var t = new Texture2D(1, 1, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
            t.SetPixel(0, 0, colour);
            t.Apply(false, true);
            return t;
        }

        // ---- the download

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetDiskFreeSpaceExW(string directory, out ulong freeToCaller, out ulong total, out ulong free);

        private static void Fail(string text)
        {
            _failure = text;
            _stage = Stage.Failed;
            _log?.LogWarning("DLSS runtime download: " + text);
        }

        private static void Remove(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                    File.Delete(path);
            }
            catch (Exception e)
            {
                _log?.LogWarning("DLSS runtime download: " + path + " could not be deleted: " + e.Message);
            }
        }

        // from the click on 同意并下载 only
        private static void Start()
        {
            if (_stage != Stage.Confirm)
                return;
            string dir = UpscaleDiagnosis.Dir;
            string final = Path.Combine(dir, DlssRuntimeFile.FileName);
            string temp = final + TempSuffix;
            if (File.Exists(final))
            {
                // put there since the panel last looked: never replaced
                UpscaleDiagnosis.Rescan();
                _stage = Stage.Idle;
                return;
            }
            // the folder must take the file: found out before anything is requested
            try
            {
                Remove(temp); // left by a run that ended with the game
                using (new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                }
            }
            catch (Exception e)
            {
                Fail("写不进插件文件夹 " + dir + "（" + e.GetType().Name + "：" + e.Message + "）。文件夹可能是只读的、被安全软件保护，或游戏装在需要管理员权限的位置。" +
                     "请去掉只读或换到有写权限的位置后再试，或者手动安装");
                return;
            }
            if (GetDiskFreeSpaceExW(dir, out ulong room, out _, out _) && room < (ulong)DlssRuntimeFile.Size + (16UL << 20))
            {
                Remove(temp);
                Fail("磁盘空间不够：插件文件夹所在的盘只剩 " + Megabytes((long)room) + " MB，需要约 " + Megabytes(DlssRuntimeFile.Size) + " MB。请腾出空间后再试");
                return;
            }
            if (_runner == null)
            {
                var host = new GameObject("KKS RT Bridge DLSS runtime download") { hideFlags = HideFlags.HideAndDontSave };
                UnityEngine.Object.DontDestroyOnLoad(host);
                _runner = host.AddComponent<Runner>();
            }
            _cancel = false;
            _received = 0;
            _stage = Stage.Downloading;
            _log?.LogInfo("DLSS runtime download: started on the player's click: " + DlssRuntimeFile.Url);
            _runner.StartCoroutine(Run(temp, final));
        }

        private sealed class VerifyJob
        {
            internal volatile bool Finished;
            internal DlssRuntimeFile.Check Result;
            internal string Detail = "";
        }

        private static IEnumerator Run(string temp, string final)
        {
            UnityWebRequest request;
            try
            {
                var handler = new DownloadHandlerFile(temp) { removeFileOnAbort = true };
                request = new UnityWebRequest(DlssRuntimeFile.Url, UnityWebRequest.kHttpVerbGET, handler, null)
                {
                    redirectLimit = 0, // another host is never followed to
                    timeout = TotalTimeoutSeconds,
                    disposeDownloadHandlerOnDispose = true,
                };
            }
            catch (Exception e)
            {
                Remove(temp);
                Fail("下载没能开始（" + e.GetType().Name + "：" + e.Message + "）。请重试，或者手动安装");
                yield break;
            }
            _request = request;
            _tempPath = temp;
            request.SendWebRequest();
            string stopped = null;
            long last = 0;
            float lastAt = Time.realtimeSinceStartup;
            while (!request.isDone)
            {
                _received = (long)request.downloadedBytes;
                if (_received != last)
                {
                    last = _received;
                    lastAt = Time.realtimeSinceStartup;
                }
                if (_cancel)
                    stopped = "cancel";
                else if (_received > DlssRuntimeFile.Size)
                    stopped = "size"; // more than the file is: not it, stopped before it fills the disk
                else if (Time.realtimeSinceStartup - lastAt > StallSeconds)
                    stopped = "stall";
                if (stopped != null)
                {
                    request.Abort();
                    break;
                }
                yield return null;
            }
            _received = (long)request.downloadedBytes;
            bool networkError = request.isNetworkError, httpError = request.isHttpError;
            long code = request.responseCode;
            string error = request.error ?? "";
            _request = null;
            request.Dispose(); // the file is closed with it
            if (stopped == "cancel")
            {
                Remove(temp);
                _stage = Stage.Idle;
                _log?.LogInfo("DLSS runtime download: cancelled, the partial file removed");
                yield break;
            }
            string failure = stopped == "stall" ? "超时：" + (int)StallSeconds + " 秒没有收到数据（已收到 " + Megabytes(_received) +
                                                  " MB）。网络可能中断或很慢，请检查网络后重试，或者手动安装"
                           : stopped == "size" ? "服务器发来的数据比这个文件应有的大小还多，已停止。可能被网络设备或代理替换了内容，请换一个网络后重试，或者手动安装"
                           : TransferFailure(networkError, httpError, code, error);
            if (failure != null)
            {
                Remove(temp);
                Fail(failure);
                yield break;
            }

            // all four checks on a worker thread (hashing 59 MB), the result picked up here
            _stage = Stage.Verifying;
            var job = new VerifyJob();
            var worker = new Thread(() =>
            {
                try
                {
                    job.Result = DlssRuntimeFile.Verify(temp, out job.Detail);
                }
                catch (Exception e)
                {
                    job.Result = DlssRuntimeFile.Check.Unreadable;
                    job.Detail = e.GetType().Name + ": " + e.Message;
                }
                job.Finished = true;
            }) { IsBackground = true, Name = "KKS RT Bridge DLSS runtime check" };
            worker.Start();
            while (!job.Finished)
                yield return null;
            if (job.Result != DlssRuntimeFile.Check.Passed)
            {
                Remove(temp);
                Fail(CheckFailure(job.Result, job.Detail));
                yield break;
            }
            // the name Streamline loads, given only now; a file of that name that appeared meanwhile is kept (File.Move
            // does not replace)
            try
            {
                if (File.Exists(final))
                    throw new IOException("the file is already there");
                File.Move(temp, final);
            }
            catch (Exception e)
            {
                bool there = File.Exists(final);
                Remove(temp);
                UpscaleDiagnosis.Rescan();
                if (there)
                {
                    // someone put one there during the download: theirs stays, ours is dropped
                    _stage = Stage.Idle;
                    _log?.LogInfo("DLSS runtime download: " + DlssRuntimeFile.FileName + " appeared in the folder meanwhile and is kept; the download was dropped");
                }
                else
                    Fail("文件已下载并通过校验，但改名为 " + DlssRuntimeFile.FileName + " 时失败（" + e.GetType().Name + "：" + e.Message +
                         "）。可能被安全软件拦住或文件夹没有写权限。请重试，或者手动安装");
                yield break;
            }
            _tempPath = null;
            UpscaleDiagnosis.Rescan();
            _stage = Stage.Done;
            _log?.LogInfo("DLSS runtime download: " + DlssRuntimeFile.FileName + " " + DlssRuntimeFile.Version + " installed (size, SHA-256, signature and " +
                          "signer checked); DLSS loads at the next start of the game");
        }

        // the request ended by itself: null when it brought the file (HTTP 200), else the cause and what to do
        private static string TransferFailure(bool networkError, bool httpError, long code, string error)
        {
            const string host = "raw.githubusercontent.com";
            string raw = error.Length > 0 ? "（" + error + "）" : "";
            string lower = error.ToLowerInvariant();
            if (lower.Contains("redirect") || (code >= 300 && code < 400))
                return "服务器要求跳转到别的地址，为安全起见没有跟随" + (code > 0 ? "（HTTP " + code + "）" : "") + raw +
                       "。可能是网络的登录页或代理改写了请求。请先确认能正常上网、换一个网络后重试，或者手动安装";
            if (networkError)
            {
                if (lower.Contains("resolve"))
                    return "没有网络，或者解析不了 " + host + raw + "。请检查网络连接和 DNS；有的网络访问不了这个地址，可以换一个网络或开代理后重试，或者手动安装";
                if (lower.Contains("ssl") || lower.Contains("tls") || lower.Contains("certificate"))
                    return "安全连接（TLS）没有建立" + raw + "。可能被防火墙、代理或安全软件拦截，或系统时间不对。请检查后重试，或者手动安装";
                if (lower.Contains("timeout") || lower.Contains("timed out"))
                    return "超时" + raw + "。网络太慢或中断了，请检查网络后重试，或者手动安装";
                if (lower.Contains("connect"))
                    return "连不上 " + host + raw + "。可能没有网络，或者被防火墙、代理拦截。请检查后重试，或者手动安装";
                return "下载中断" + raw + "。请检查网络后重试，或者手动安装";
            }
            if (httpError || code != 200)
            {
                if (code == 404)
                    return "NVIDIA 的仓库里这个地址上没有文件了（HTTP 404），这个版本可能已被移走。请手动安装";
                if (code == 403 || code == 429)
                    return "服务器拒绝了请求（HTTP " + code + "）：可能被限流，或被网络设备拦截。请过一会儿重试，或者手动安装";
                if (code >= 500)
                    return "服务器暂时出错（HTTP " + code + "）。请过一会儿重试，或者手动安装";
                return "服务器没有给出文件（HTTP " + code + "）" + raw + "。请重试，或者手动安装";
            }
            return null;
        }

        private static string CheckFailure(DlssRuntimeFile.Check check, string detail)
        {
            string found = string.IsNullOrEmpty(detail) ? "" : "（" + detail + "）";
            string end = "下载的文件已删除，没有安装。";
            switch (check)
            {
                case DlssRuntimeFile.Check.Size:
                    return "校验不过：文件大小不对" + found + "。下载可能不完整，或内容被替换。" + end + "请重试，或者手动安装";
                case DlssRuntimeFile.Check.Hash:
                    return "校验不过：SHA-256 不对" + found + "。内容在传输中损坏或被替换。" + end + "请换一个网络后重试，或者手动安装";
                case DlssRuntimeFile.Check.Signature:
                    return "校验不过：数字签名无效" + found + "。校验不联网，只用本机已有的证书；这台电脑可能缺少对应的根证书（可通过 Windows 更新补上）。" + end +
                           "请手动安装";
                case DlssRuntimeFile.Check.Signer:
                    return "校验不过：签名者不是 NVIDIA Corporation" + found + "。" + end + "请手动安装";
                default:
                    return "校验不过：下载的文件读不出来" + found + "。可能被安全软件隔离或占用。" + end + "请检查安全软件后重试，或者手动安装";
            }
        }

        /// <summary>Drives the download's coroutine; when the game quits in the middle, the request is stopped and the partial
        /// file removed (while the worker thread still reads it the delete fails: the next download removes it first).</summary>
        private sealed class Runner : MonoBehaviour
        {
            private void OnDestroy()
            {
                UnityWebRequest request = _request;
                _request = null;
                if (request != null)
                {
                    try
                    {
                        request.Abort();
                        request.Dispose();
                    }
                    catch (Exception)
                    {
                    }
                }
                if (_stage == Stage.Downloading || _stage == Stage.Verifying)
                {
                    Remove(_tempPath);
                    _stage = Stage.Idle;
                }
            }
        }
    }
}

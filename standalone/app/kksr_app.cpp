// KKSR.exe - the standalone renderer's own program (WP9 step 2, 2026-12-13: the process is ours, KKS is
// a library in it, its exe is not started).
//
// KoikatsuSunshine.exe is a stub: its one import from the engine is UnityMain. This program loads the engine itself
// (UnityPlayer.dll beside it), and with it Mono, the game's assemblies and the plugins, and calls that one function. What the stub
// decided is decided here: when the engine is loaded, with what command line, what else runs in the process.
//
// Two names are read from a program's own: the engine's data folder (<name>_Data beside the exe: the instance has a junction
// KKSR_Data to KoikatsuSunshine_Data, KKSRStudio_Data to CharaStudio_Data) and BepInEx's process name, by which 24 plugin DLLs
// choose the game they are for (standalone/patcher/ProcessName.cs names it KoikatsuSunshine / CharaStudio there).
//
// The engine's log: the stub's command line is the one BepInEx's loader extends with -logFile output_log.txt (it hooks the stub's
// imports); ours it does not, and the log went to LocalLow's Player.log. Said here instead, unless the caller says it.
//
// The life of the process (2026-12-13): its children (the engine's crash handler, BepInEx's splash) are in a job that ends with
// it; and with -kksr-owner <pid> it ends when the script that started it has gone - the game asked to close (WM_CLOSE to its own
// windows, the engine quits as from its title bar), ended after 30 s if it has not. A game left serving for the next script is
// started without an owner. The way out (2026-12-13, app_life_check.py: WM_CLOSE met the game's "quit?" dialog and the process
// was ended from outside 30 s later): a "quit" for the host's command channel (<session>\host\inbox), which has the bot leave as
// after its own quit command - the dead script's settings put back - and only then the window's close; ended after 120 s. Before, a launcher that died left its game running until its bot's idle time.
//
// So far: the engine loaded and run, app.json written into the session's folder (-kksr <folder>). Next: the frames' clock and the
// window from here.
#define _CRT_SECURE_NO_WARNINGS
#include <windows.h>
#include <shellapi.h>
#include <stdio.h>
#include <string>

extern "C" { // as the stub: the big card, not the processor's
__declspec(dllexport) DWORD NvOptimusEnablement = 1;
__declspec(dllexport) int AmdPowerXpressRequestHighPerformance = 1;
}

using UnityMainFn = int(__stdcall*)(HINSTANCE, HINSTANCE, LPWSTR, int);

static double Now()
{
    LARGE_INTEGER a, f;
    QueryPerformanceCounter(&a);
    QueryPerformanceFrequency(&f);
    return a.QuadPart * 1000.0 / f.QuadPart;
}

static std::wstring Argument(const wchar_t* name)
{
    int n = 0;
    std::wstring value;
    if (LPWSTR* v = CommandLineToArgvW(GetCommandLineW(), &n))
    {
        for (int i = 1; i + 1 < n; i++)
            if (!_wcsicmp(v[i], name))
                value = v[i + 1];
        LocalFree(v);
    }
    return value;
}

static void Note(const std::wstring& session, const wchar_t* text)
{
    if (session.empty())
        return;
    if (FILE* f = _wfopen((session + L"\\app.log").c_str(), L"a, ccs=UTF-8"))
    {
        SYSTEMTIME t;
        GetLocalTime(&t);
        fwprintf(f, L"%02d:%02d:%02d %s\n", t.wHour, t.wMinute, t.wSecond, text);
        fclose(f);
    }
}

static BOOL CALLBACK CloseOwn(HWND window, LPARAM)
{
    DWORD pid = 0;
    GetWindowThreadProcessId(window, &pid);
    if (pid == GetCurrentProcessId())
        PostMessageW(window, WM_CLOSE, 0, 0);
    return TRUE;
}

struct Owner
{
    HANDLE process;
    std::wstring session;
};

static DWORD WINAPI WatchOwner(void* arg)
{
    auto* o = static_cast<Owner*>(arg);
    WaitForSingleObject(o->process, INFINITE);
    Note(o->session, L"the script that started this program has ended: the host asked to quit");
    if (!o->session.empty())
    {
        std::wstring inbox = o->session + L"\\host\\inbox";
        CreateDirectoryW((o->session + L"\\host").c_str(), nullptr);
        CreateDirectoryW(inbox.c_str(), nullptr);
        if (FILE* f = _wfopen((inbox + L"\\~quit.tmp").c_str(), L"w"))
        {
            fputs("{\"id\": \"quit\", \"cmd\": \"quit\"}", f);
            fclose(f);
            MoveFileExW((inbox + L"\\~quit.tmp").c_str(), (inbox + L"\\~quit.json").c_str(), MOVEFILE_REPLACE_EXISTING);
        }
    }
    Sleep(60000);
    Note(o->session, L"not ended 60 s later: its windows asked to close");
    EnumWindows(CloseOwn, 0);
    Sleep(60000);
    Note(o->session, L"not ended 120 s later: ended");
    TerminateProcess(GetCurrentProcess(), 71);
    return 0;
}

static int Fail(const std::wstring& session, const wchar_t* what)
{
    wchar_t text[600];
    swprintf_s(text, L"KKSR: %s (%lu)", what, GetLastError());
    OutputDebugStringW(text);
    if (!session.empty())
        if (FILE* f = _wfopen((session + L"\\app_failed.txt").c_str(), L"w, ccs=UTF-8"))
        {
            fputws(text, f);
            fclose(f);
        }
    return 70;
}

int WINAPI wWinMain(HINSTANCE self, HINSTANCE, LPWSTR line, int show)
{
    const double began = Now();
    const std::wstring session = Argument(L"-kksr");
    // the children with this process: a job that ends them when it ends (nested jobs: Windows 8 and later)
    if (HANDLE job = CreateJobObjectW(nullptr, nullptr))
    {
        JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits = {};
        limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, &limits, sizeof limits) || !AssignProcessToJobObject(job, GetCurrentProcess()))
            Note(session, L"no job for the children: they may outlive the program");
    }
    const std::wstring owner = Argument(L"-kksr-owner");
    if (!owner.empty())
        if (HANDLE h = OpenProcess(SYNCHRONIZE, FALSE, wcstoul(owner.c_str(), nullptr, 10)))
        {
            static Owner o;
            o = {h, session};
            CloseHandle(CreateThread(nullptr, 0, WatchOwner, &o, 0, nullptr));
        }
        else
            Note(session, L"-kksr-owner: that process is gone already");
    wchar_t path[32768];
    GetModuleFileNameW(nullptr, path, 32768);
    std::wstring folder = path;
    folder.resize(folder.find_last_of(L'\\'));
    SetCurrentDirectoryW(folder.c_str()); // the game's relative paths (UserData, abdata)
    // the engine's own folder first for what it imports: BepInEx's loader is the winhttp.dll there
    HMODULE engine = LoadLibraryExW((folder + L"\\UnityPlayer.dll").c_str(), nullptr, LOAD_WITH_ALTERED_SEARCH_PATH);
    if (!engine)
        return Fail(session, L"UnityPlayer.dll not loaded");
    auto run = reinterpret_cast<UnityMainFn>(GetProcAddress(engine, "UnityMain"));
    if (!run)
        return Fail(session, L"no UnityMain in UnityPlayer.dll");
    if (!session.empty())
        if (FILE* f = _wfopen((session + L"\\app.json").c_str(), L"w, ccs=UTF-8"))
        {
            for (wchar_t* c = path; *c; c++)
                if (*c == L'\\')
                    *c = L'/';
            fwprintf(f, L"{\"program\": \"%s\", \"pid\": %lu, \"engineLoadedMs\": %.1f}\n", path, GetCurrentProcessId(), Now() - began);
            fclose(f);
        }
    std::wstring command = line ? line : L"";
    if (command.find(L"-logFile") == std::wstring::npos && command.find(L"-logfile") == std::wstring::npos)
        command += L" -logFile \"" + folder + L"\\output_log.txt\"";
    return run(self, nullptr, &command[0], show);
}

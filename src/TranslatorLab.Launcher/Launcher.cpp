#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <cwchar>

namespace
{
    constexpr DWORD PathCapacity = 32768;
    constexpr wchar_t AppDirectory[] = L"\\app";
    constexpr wchar_t AppFileName[] = L"\\TranslatorLab.App.exe";
    wchar_t executablePath[PathCapacity];
    wchar_t workingDirectory[PathCapacity];
    wchar_t commandLine[PathCapacity];
    wchar_t errorMessage[PathCapacity + 512];

    int ShowLaunchError(DWORD errorCode, const wchar_t* target)
    {
        const bool chinese = PRIMARYLANGID(GetUserDefaultUILanguage()) == LANG_CHINESE;
        const wchar_t* explanation = chinese
            ? L"无法打开实时翻译器。请先完整解压软件包，并保留 app 文件夹。\n\n程序位置：%ls\nWindows 错误代码：%lu"
            : L"Unable to open Live Translator. Extract the complete package and keep its app folder.\n\nApplication: %ls\nWindows error code: %lu";
        _snwprintf_s(errorMessage, _countof(errorMessage), _TRUNCATE,
            explanation, target ? target : L"app\\TranslatorLab.App.exe", errorCode);
        MessageBoxW(nullptr, errorMessage, L"TranslatorLAB", MB_OK | MB_ICONERROR);
        return static_cast<int>(errorCode ? errorCode : ERROR_GEN_FAILURE);
    }
}

int WINAPI wWinMain(HINSTANCE, HINSTANCE, PWSTR arguments, int)
{
    const DWORD length = GetModuleFileNameW(nullptr, executablePath, PathCapacity);
    if (length == 0 || length >= PathCapacity)
        return ShowLaunchError(length == 0 ? GetLastError() : ERROR_FILENAME_EXCED_RANGE, nullptr);

    wchar_t* separator = wcsrchr(executablePath, L'\\');
    if (!separator)
        return ShowLaunchError(ERROR_BAD_PATHNAME, nullptr);
    *separator = L'\0';

    // An interrupted transaction must be recovered before loading a mixed WinUI runtime.
    if (wcslen(executablePath) + 64 >= PathCapacity)
        return ShowLaunchError(ERROR_FILENAME_EXCED_RANGE, nullptr);
    wcscpy_s(workingDirectory, executablePath);
    wcscat_s(workingDirectory, L"\\diagnostics\\update.pending");
    if (GetFileAttributesW(workingDirectory) != INVALID_FILE_ATTRIBUTES)
    {
        wcscpy_s(workingDirectory, executablePath);
        wcscat_s(workingDirectory, AppDirectory);
        wcscpy_s(executablePath, workingDirectory);
        wcscat_s(executablePath, L"\\TranslatorLab.Updater.exe");
        _snwprintf_s(commandLine, _countof(commandLine), _TRUNCATE, L"\"%ls\" --recover", executablePath);
        STARTUPINFOW startup{};
        startup.cb = sizeof(startup);
        PROCESS_INFORMATION child{};
        if (!CreateProcessW(executablePath, commandLine, nullptr, nullptr, FALSE, 0,
            nullptr, workingDirectory, &startup, &child))
            return ShowLaunchError(GetLastError(), executablePath);
        CloseHandle(child.hThread);
        CloseHandle(child.hProcess);
        return 0;
    }

    const size_t rootLength = wcslen(executablePath);
    const size_t directoryLength = rootLength + wcslen(AppDirectory);
    const size_t targetLength = directoryLength + wcslen(AppFileName);
    const size_t argumentsLength = arguments ? wcslen(arguments) : 0;
    // CreateProcessW permits at most 32,767 UTF-16 code units including NUL.
    const size_t commandLength = targetLength + 2 + (argumentsLength ? argumentsLength + 1 : 0);
    if (targetLength >= PathCapacity || commandLength + 1 > 32767)
        return ShowLaunchError(ERROR_FILENAME_EXCED_RANGE, nullptr);

    wcscpy_s(workingDirectory, executablePath);
    wcscat_s(workingDirectory, AppDirectory);
    wcscpy_s(executablePath, workingDirectory);
    wcscat_s(executablePath, AppFileName);

    // Replace only argv[0]. The original argument tail remains byte-for-byte
    // (UTF-16 code-unit-for-code-unit) intact, including quoting and backslashes.
    wcscpy_s(commandLine, L"\"");
    wcscat_s(commandLine, executablePath);
    wcscat_s(commandLine, L"\"");
    if (argumentsLength)
    {
        wcscat_s(commandLine, L" ");
        wcscat_s(commandLine, arguments);
    }

    STARTUPINFOW startup{};
    startup.cb = sizeof(startup);
    PROCESS_INFORMATION child{};
    // Explicit application path, no shell/PATH search, no inherited handles.
    // The packaged target is a Windows GUI application, so no console is created.
    if (!CreateProcessW(executablePath, commandLine, nullptr, nullptr, FALSE, 0,
        nullptr, workingDirectory, &startup, &child))
        return ShowLaunchError(GetLastError(), executablePath);

    CloseHandle(child.hThread);
    CloseHandle(child.hProcess);
    return 0; // The WinUI process owns its own lifetime; no resident launcher.
}

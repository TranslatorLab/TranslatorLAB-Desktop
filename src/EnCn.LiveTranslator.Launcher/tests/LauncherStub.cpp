#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shellapi.h>
#include <cwchar>

namespace
{
    bool WriteBytes(HANDLE file, const void* value, DWORD size)
    {
        DWORD written = 0;
        return WriteFile(file, value, size, &written, nullptr) && written == size;
    }
    bool WriteString(HANDLE file, const wchar_t* value)
    {
        const DWORD length = static_cast<DWORD>(wcslen(value));
        return WriteBytes(file, &length, sizeof(length)) && WriteBytes(file, value, length * sizeof(wchar_t));
    }
}

int WINAPI wWinMain(HINSTANCE, HINSTANCE, PWSTR arguments, int)
{
    wchar_t reportPath[32768];
    wchar_t currentDirectory[32768];
    wchar_t executablePath[32768];
    wchar_t delayText[32];
    if (!GetEnvironmentVariableW(L"EN_CN_LAUNCHER_TEST_REPORT", reportPath, 32768)) return 1;
    GetCurrentDirectoryW(32768, currentDirectory);
    GetModuleFileNameW(nullptr, executablePath, 32768);
    const HANDLE report = CreateFileW(reportPath, GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (report == INVALID_HANDLE_VALUE) return 2;
    int argumentCount = 0;
    LPWSTR* argumentValues = CommandLineToArgvW(GetCommandLineW(), &argumentCount);
    if (!argumentValues) { CloseHandle(report); return 3; }
    const DWORD magic = 0x314C5445;
    const DWORD processId = GetCurrentProcessId();
    const DWORD count = static_cast<DWORD>(argumentCount);
    bool ok = WriteBytes(report, &magic, sizeof(magic)) && WriteBytes(report, &processId, sizeof(processId)) &&
        WriteBytes(report, &count, sizeof(count)) && WriteString(report, currentDirectory) &&
        WriteString(report, executablePath) && WriteString(report, arguments);
    for (int index = 0; index < argumentCount && ok; ++index) ok = WriteString(report, argumentValues[index]);
    LocalFree(argumentValues);
    FlushFileBuffers(report);
    CloseHandle(report);
    if (GetEnvironmentVariableW(L"EN_CN_LAUNCHER_TEST_DELAY_MS", delayText, 32))
        Sleep(static_cast<DWORD>(wcstoul(delayText, nullptr, 10)));
    return ok ? 0 : 4;
}

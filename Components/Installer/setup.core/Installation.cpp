#include "Installation.h"
#include <shlobj.h>
#include <shellapi.h>
#include <shobjidl.h>
#include <propkey.h>
#include <propvarutil.h>
#include <sddl.h>
#include <tlhelp32.h>
#include <fstream>
#include <sstream>
#include <set>
#include <algorithm>
#include <memory>
#include <array>
#include <string_view>

namespace setup {
std::wstring Wide(const std::string& value) {
    if (value.empty()) return {};
    int length = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, value.data(), static_cast<int>(value.size()), nullptr, 0);
    Check(length > 0, "UTF8");
    std::wstring result(length, 0);
    Check(MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, value.data(), static_cast<int>(value.size()), result.data(), length) != 0, "UTF8");
    return result;
}
std::string Utf8(const std::wstring& value) {
    if (value.empty()) return {};
    int length = WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, value.data(), static_cast<int>(value.size()), nullptr, 0, nullptr, nullptr);
    Check(length > 0, "UTF16");
    std::string result(length, 0);
    Check(WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, value.data(), static_cast<int>(value.size()), result.data(), length, nullptr, nullptr) != 0, "UTF16");
    return result;
}
void Check(bool result, const char* operation) {
    if (!result) throw std::runtime_error(std::string(operation) + " (" + std::to_string(GetLastError()) + ")");
}
DirectoryLease::DirectoryLease(const fs::path& root) {
    installation.value = CreateFileW((root / L"._install_lock").c_str(), GENERIC_READ | GENERIC_WRITE | DELETE, 0, nullptr, OPEN_ALWAYS, FILE_ATTRIBUTE_TEMPORARY | FILE_FLAG_DELETE_ON_CLOSE, nullptr);
    Check(installation.value != INVALID_HANDLE_VALUE, "InstallationInProgress");
    update.value = CreateFileW((root / L"._update_lock").c_str(), GENERIC_READ | GENERIC_WRITE | DELETE, 0, nullptr, OPEN_ALWAYS, FILE_ATTRIBUTE_TEMPORARY | FILE_FLAG_DELETE_ON_CLOSE, nullptr);
    Check(update.value != INVALID_HANDLE_VALUE, "UpdateInProgress");
}
OwnerLease::OwnerLease(const std::wstring& owner) {
    mutex.value = CreateMutexW(nullptr, FALSE, (L"Global\\EricWorkHub.Setup." + owner).c_str());
    Check(mutex.value != nullptr, "OpenSetupLease");
    auto result = WaitForSingleObject(mutex.value, 0);
    Check(result == WAIT_OBJECT_0 || result == WAIT_ABANDONED, "InstallationInProgress");
}
OwnerLease::~OwnerLease() { ReleaseMutex(mutex.value); }
std::vector<unsigned char> Resource(int id) {
    HRSRC entry = FindResourceW(nullptr, MAKEINTRESOURCEW(id), RT_RCDATA);
    Check(entry != nullptr, "FindResource");
    DWORD size = SizeofResource(nullptr, entry);
    auto data = static_cast<const unsigned char*>(LockResource(LoadResource(nullptr, entry)));
    Check(data != nullptr && size > 0, "LoadResource");
    return { data, data + size };
}
std::wstring Text(const std::string& key) {
    static const auto strings = [] {
        auto bytes = Resource(101);
        std::istringstream stream(std::string(bytes.begin(), bytes.end()));
        std::map<std::string, std::wstring> result;
        bool active = false;
        std::string language = PRIMARYLANGID(GetUserDefaultUILanguage()) == LANG_CHINESE ? "Zh-CN:" : "EN:";
        for (std::string line; std::getline(stream, line);) {
            if (!line.empty() && line.back() == '\r') line.pop_back();
            if (!line.empty() && line[0] != ' ') active = line == language;
            if (!active || line.rfind("  Installer_", 0) != 0) continue;
            auto colon = line.find(':');
            auto first = line.find('"', colon + 1), last = line.rfind('"');
            if (first == std::string::npos || first == last) throw std::runtime_error("TEXT_RESOURCE_INVALID");
            std::string value;
            for (auto i = first + 1; i < last; ++i) {
                if (line[i] == '\\') {
                    if (++i >= last) throw std::runtime_error("TEXT_RESOURCE_ESCAPE");
                    value += line[i] == 'n' ? '\n' : line[i] == 'r' ? '\r' : line[i] == 't' ? '\t' : line[i];
                } else value += line[i];
            }
            result.emplace(line.substr(2, colon - 2), Wide(value));
        }
        return result;
    }();
    auto found = strings.find(key);
    return found == strings.end() ? Wide(key) : found->second;
}
std::wstring Self() {
    std::wstring path(32768, 0);
    DWORD length = GetModuleFileNameW(nullptr, path.data(), static_cast<DWORD>(path.size()));
    Check(length > 0 && length < path.size(), "GetModuleFileName");
    path.resize(length);
    return path;
}
std::wstring Sid() {
    Handle token;
    Check(OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token.value) != 0, "OpenProcessToken");
    DWORD length = 0;
    GetTokenInformation(token.value, TokenUser, nullptr, 0, &length);
    std::vector<unsigned char> data(length);
    Check(GetTokenInformation(token.value, TokenUser, data.data(), length, &length) != 0, "GetTokenInformation");
    LPWSTR sid = nullptr;
    Check(ConvertSidToStringSidW(reinterpret_cast<TOKEN_USER*>(data.data())->User.Sid, &sid) != 0, "ConvertSidToStringSid");
    std::wstring result(sid);
    LocalFree(sid);
    return result;
}
std::wstring Guid() {
    GUID guid{};
    Check(SUCCEEDED(CoCreateGuid(&guid)), "CoCreateGuid");
    wchar_t buffer[40]{};
    Check(StringFromGUID2(guid, buffer, 40) > 0, "StringFromGUID2");
    std::wstring result;
    for (wchar_t c : std::wstring(buffer)) if (c != L'{' && c != L'}' && c != L'-') result += c;
    return result;
}
std::wstring Folder(REFKNOWNFOLDERID id, DWORD flags) {
    PWSTR path = nullptr;
    Check(SUCCEEDED(SHGetKnownFolderPath(id, flags, nullptr, &path)), "SHGetKnownFolderPath");
    std::wstring result(path);
    CoTaskMemFree(path);
    return result;
}
static bool Same(const fs::path& first, const fs::path& second) { return _wcsicmp(first.c_str(), second.c_str()) == 0; }
fs::path Owned(const fs::path& root, const std::wstring& relative) {
    if (relative.empty() || relative.find_first_of(L":\r\n\t") != std::wstring::npos) throw std::runtime_error("INVALID_OWNED_PATH");
    fs::path path(relative);
    if (path.is_absolute() || path.has_root_path()) throw std::runtime_error("INVALID_OWNED_PATH");
    for (const auto& part : path) {
        std::wstring name = part.wstring();
        if (name == L".." || name == L"." || name.empty() || name.back() == L'.' || name.back() == L' ' || name.find_first_of(L"<>\"|?*") != std::wstring::npos) throw std::runtime_error("INVALID_OWNED_PATH");
    }
    std::wstring top = path.begin()->wstring();
    if (_wcsicmp(top.c_str(), L"Data") == 0 || _wcsicmp(top.c_str(), L"Cache") == 0 || _wcsicmp(top.c_str(), L"storage.mode") == 0) throw std::runtime_error("USER_DATA_PATH");
    fs::path full = (root / path).lexically_normal();
    for (auto current = full; current.wstring().size() >= root.wstring().size(); current = current.parent_path()) {
        DWORD attributes = GetFileAttributesW(current.c_str());
        if (attributes != INVALID_FILE_ATTRIBUTES && (attributes & FILE_ATTRIBUTE_REPARSE_POINT)) throw std::runtime_error("REPARSE_POINT");
        if (current == root || current == current.parent_path()) break;
    }
    return full;
}
static fs::path ExpandedPath(const std::wstring& value) {
    std::wstring expanded(32768, 0);
    DWORD length = ExpandEnvironmentStringsW(value.c_str(), expanded.data(), static_cast<DWORD>(expanded.size()));
    Check(length > 1 && length <= expanded.size(), "ExpandEnvironmentStrings");
    expanded.resize(length - 1);
    fs::path root(expanded);
    if (!root.is_absolute()) throw std::runtime_error(Utf8(Text("Installer_InvalidDirectory")));
    root = root.lexically_normal();
    while (root != root.root_path() && root.filename().empty()) root = root.parent_path();
    return root;
}
std::wstring DefaultRoot() {
    return (fs::path(Folder(FOLDERID_LocalAppData)) / L"Programs" / L"EricSoft" / Product).wstring();
}
std::wstring Destination(const std::wstring& value) {
    if (value.empty()) throw std::runtime_error(Utf8(Text("Installer_InvalidDirectory")));
    auto root = ExpandedPath(value);
    if (!Same(root.filename(), Product)) root /= Product;
    return ValidateRoot(root.wstring());
}
bool SupportedSystem() {
    USHORT guest = 0, host = 0;
    wchar_t build[16]{};
    DWORD bytes = sizeof(build);
    return IsWow64Process2(GetCurrentProcess(), &guest, &host) && host == IMAGE_FILE_MACHINE_AMD64
        && RegGetValueW(HKEY_LOCAL_MACHINE, L"SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion", L"CurrentBuildNumber",
            RRF_RT_REG_SZ | RRF_SUBKEY_WOW6464KEY, nullptr, build, &bytes) == ERROR_SUCCESS
        && wcstoul(build, nullptr, 10) >= 26100;
}
int CompareVersions(const std::wstring& installed, const std::wstring& target) {
    auto parts = [](const std::wstring& value) {
        std::array<unsigned, 3> version{};
        wchar_t extra{};
        if (swscanf_s(value.c_str(), L"%u.%u.%u%c", &version[0], &version[1], &version[2], &extra, 1u) != 3)
            throw std::runtime_error("INVALID_INSTALL_VERSION");
        return version;
    };
    auto current = parts(installed), next = parts(target);
    return current < next ? -1 : current > next ? 1 : 0;
}
std::wstring ValidateRoot(const std::wstring& value) {
    auto root = ExpandedPath(value);
    if (root == root.root_path() || root.root_name().wstring().size() != 2 || root.root_name().wstring().back() != L':')
        throw std::runtime_error(Utf8(Text("Installer_InvalidDirectory")));
    for (const auto& id : { FOLDERID_Profile, FOLDERID_LocalAppData, FOLDERID_RoamingAppData, FOLDERID_ProgramData, FOLDERID_Desktop, FOLDERID_Programs, FOLDERID_ProgramFiles, FOLDERID_ProgramFilesX86 })
        if (Same(root, Folder(id))) throw std::runtime_error(Utf8(Text("Installer_InvalidDirectory")));
    auto windows = Folder(FOLDERID_Windows);
    if (Same(root, windows) || _wcsnicmp(root.c_str(), (windows + L"\\").c_str(), windows.size() + 1) == 0) throw std::runtime_error(Utf8(Text("Installer_InvalidDirectory")));
    for (auto parent = root; parent != parent.root_path(); parent = parent.parent_path()) {
        DWORD attributes = GetFileAttributesW(parent.c_str());
        if (attributes != INVALID_FILE_ATTRIBUTES && (attributes & FILE_ATTRIBUTE_REPARSE_POINT)) throw std::runtime_error("REPARSE_POINT");
    }
    Owned(root, L"EricWorkHub.exe");
    return root.wstring();
}
std::vector<std::wstring> ReadLines(const fs::path& path) {
    std::ifstream input(path, std::ios::binary);
    if (!input) throw std::runtime_error("READ_MANIFEST_FAILED");
    std::vector<std::wstring> result;
    for (std::string line; std::getline(input, line);) { if (!line.empty() && line.back() == '\r') line.pop_back(); if (!line.empty()) result.push_back(Wide(line)); }
    if (input.bad()) throw std::runtime_error("READ_MANIFEST_FAILED");
    return result;
}
void WriteLines(const fs::path& path, const std::vector<std::wstring>& lines) {
    Handle output(CreateFileW(path.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr));
    Check(output.value != INVALID_HANDLE_VALUE, "CreateFile");
    for (const auto& line : lines) {
        auto bytes = Utf8(line) + "\n";
        DWORD written = 0;
        Check(WriteFile(output.value, bytes.data(), static_cast<DWORD>(bytes.size()), &written, nullptr) != 0 && written == bytes.size(), "WriteFile");
    }
    Check(FlushFileBuffers(output.value) != 0, "FlushFileBuffers");
}
void Log(const std::wstring& message) noexcept {
    try {
        wchar_t temporary[32768]{};
        Check(GetTempPathW(32768, temporary) > 0, "GetTempPath");
        fs::path folder = fs::path(temporary) / L"eric" / L"ericworkhub" / L"setup";
        fs::create_directories(folder);
        std::ofstream output(folder / (std::to_wstring(GetCurrentProcessId()) + L".log"), std::ios::app | std::ios::binary);
        SYSTEMTIME time{};
        GetSystemTime(&time);
        output << time.wYear << '-' << time.wMonth << '-' << time.wDay << ' ' << time.wHour << ':' << time.wMinute << ':' << time.wSecond << "Z " << Utf8(message) << '\n';
    } catch (...) {}
}
std::wstring Quote(const std::wstring& value) {
    std::wstring result = L"\"";
    size_t slashes = 0;
    for (wchar_t c : value) {
        if (c == L'\\') { ++slashes; continue; }
        result.append(slashes * (c == L'"' ? 2 : 1), L'\\');
        slashes = 0;
        if (c == L'"') result += L'\\';
        result += c;
    }
    result.append(slashes * 2, L'\\');
    return result + L'"';
}
Options Parse(bool& quiet, bool uninstall) {
    int count = 0;
    LPWSTR* values = CommandLineToArgvW(GetCommandLineW(), &count);
    Check(values != nullptr, "CommandLineToArgv");
    std::unique_ptr<LPWSTR, decltype(&LocalFree)> arguments(values, LocalFree);
    Options result;
    result.owner = Sid();
    for (int i = 1; i < count; ++i) if (std::wstring_view(values[i]) == L"--quiet") quiet = true;
    std::set<std::wstring> seen;
    const auto invalid = [] { return std::runtime_error(Utf8(Text("Installer_InvalidArguments"))); };
    for (int i = 1; i < count; ++i) {
        std::wstring key(values[i]);
        if (!seen.insert(key).second) throw invalid();
        if (key == L"--help") result.help = true;
        else if (key == L"--quiet") result.quiet = true;
        else if (key == L"--stage") result.stage = true;
        else if (key == L"--recover") result.recover = true;
        else if (!uninstall && key == L"--desktop") result.desktop = true;
        else if (uninstall && key == L"--keep-settings") result.keepSettings = true;
        else if (key == L"--directory" || key == L"--owner-sid" || key == L"--cancel-file") {
            if (++i == count) throw invalid();
            if (key == L"--directory") result.root = values[i];
            else if (key == L"--owner-sid") result.owner = values[i];
            else result.cancelFile = values[i];
        }
        else if (!uninstall && key == L"--update") result.update = true;
        else if (!uninstall && key == L"--reinstall") result.reinstall = true;
        else if (uninstall && key == L"--worker") result.worker = true;
        else if (uninstall && key == L"--parent" && ++i < count) {
            size_t parsed = 0;
            result.parent = std::stoul(values[i], &parsed);
            if (!result.parent || parsed != wcslen(values[i])) throw invalid();
        } else throw invalid();
    }
    if (result.help && seen.size() == 1) return result;
    if ((result.stage && (!result.quiet || !IsUserAnAdmin() || result.root.empty()))
        || (result.recover && (!result.stage || result.update || result.reinstall))
        || (!result.stage && (seen.contains(L"--owner-sid") || !result.cancelFile.empty()))
        || (!uninstall && (result.update && result.reinstall))
        || (!uninstall && result.quiet != (result.update || result.reinstall || result.stage))
        || (uninstall && (result.quiet != result.stage || (result.stage && !result.worker)
            || (!result.stage && (result.keepSettings || !result.root.empty() || result.worker != (result.parent != 0))))))
        throw invalid();
    PSID parsed = nullptr;
    if (!ConvertStringSidToSidW(result.owner.c_str(), &parsed)) throw invalid();
    LocalFree(parsed);
    return result;
}
void CheckCancelled(const Options& options) {
    if ((options.cancellation && options.cancellation->load())
        || (!options.cancelFile.empty() && GetFileAttributesW(options.cancelFile.c_str()) != INVALID_FILE_ATTRIBUTES))
        throw std::runtime_error("INSTALL_CANCELLED");
}
static std::wstring UserPath(const std::wstring& owner, const wchar_t* path, HKEY& hive) {
    if (owner == Sid()) { hive = HKEY_CURRENT_USER; return path; }
    hive = HKEY_USERS;
    return owner + L"\\" + path;
}
static std::wstring Get(HKEY key, const wchar_t* name) {
    DWORD type = 0, bytes = 0;
    if (RegQueryValueExW(key, name, nullptr, &type, nullptr, &bytes) != ERROR_SUCCESS || type != REG_SZ || bytes < 2 || bytes > 65536) return {};
    std::wstring value(bytes / 2, 0);
    if (RegQueryValueExW(key, name, nullptr, &type, reinterpret_cast<BYTE*>(value.data()), &bytes) != ERROR_SUCCESS) return {};
    while (!value.empty() && value.back() == 0) value.pop_back();
    return value;
}
bool LegacyInstallation(const std::wstring& owner) {
    Key key;
    HKEY hive;
    auto path = UserPath(owner, L"Software\\EricSoft\\EricWorkHub\\Installation", hive);
    return RegOpenKeyExW(hive, path.c_str(), 0, KEY_QUERY_VALUE, &key.value) == ERROR_SUCCESS && !Get(key.value, L"Path").empty();
}
Record ReadRegistration(const std::wstring& owner) {
    HKEY hive;
    auto path = UserPath(owner, UninstallKey, hive);
    Key key;
    LSTATUS opened = RegOpenKeyExW(hive, path.c_str(), 0, KEY_READ, &key.value);
    if (opened == ERROR_FILE_NOT_FOUND || opened == ERROR_PATH_NOT_FOUND) return {};
    Check(opened == ERROR_SUCCESS, "RegOpenKeyEx");
    Record record;
    record.owner = owner;
    record.root = Get(key.value, L"InstallLocation");
    record.id = Get(key.value, L"InstallId");
    if (record.id.size() != 32 || record.id.find_first_not_of(L"0123456789abcdefABCDEF") != std::wstring::npos || Get(key.value, L"OwnerSid") != owner || record.root.empty()) return {};
    record.desktop = Get(key.value, L"DesktopShortcut");
    record.menu = Get(key.value, L"StartMenuShortcut");
    record.version = Get(key.value, L"DisplayVersion");
    record.date = Get(key.value, L"InstallDate");
    DWORD bytes = sizeof(record.size);
    RegGetValueW(key.value, nullptr, L"EstimatedSize", RRF_RT_REG_DWORD, nullptr, &record.size, &bytes);
    return record;
}
Record Find(const std::wstring& root, const std::wstring& owner) {
    auto record = ReadRegistration(owner);
    if (!record || !Same(ValidateRoot(record.root), ValidateRoot(root))
        || !fs::is_regular_file(Owned(root, L"Uninstall.exe"))
        || !fs::is_regular_file(Owned(root, L"EricWorkHub.exe"))
        || !fs::is_regular_file(Owned(root, Manifest))) return {};
    return record;
}
Record RegisteredInstallation(const std::wstring& owner) {
    auto record = ReadRegistration(owner);
    if (!record) return {};
    try { return Find(record.root, owner); }
    catch (const std::exception&) { Log(L"Ignored invalid installation path in registry"); return {}; }
}
ShortcutLocations UserShortcuts(const Options& options) {
    if (options.shortcuts) return *options.shortcuts;
    if (options.owner == Sid()) return {
        (fs::path(Folder(FOLDERID_Desktop, KF_FLAG_DONT_VERIFY)) / L"EricWorkHub.lnk").wstring(),
        (fs::path(Folder(FOLDERID_Programs, KF_FLAG_DONT_VERIFY)) / L"EricWorkHub.lnk").wstring()
    };
    HKEY hive;
    auto path = UserPath(options.owner, L"Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\Shell Folders", hive);
    Key key;
    Check(RegOpenKeyExW(hive, path.c_str(), 0, KEY_READ, &key.value) == ERROR_SUCCESS, "OpenUserShellFolders");
    auto desktop = Get(key.value, L"Desktop"), menu = Get(key.value, L"Programs");
    if (!fs::path(desktop).is_absolute() || !fs::path(menu).is_absolute()) throw std::runtime_error("INSTALL_SHORTCUT_FOLDER_MISSING");
    return {(fs::path(desktop) / L"EricWorkHub.lnk").wstring(), (fs::path(menu) / L"EricWorkHub.lnk").wstring()};
}
Record SelectInstallation(Options& options) {
    auto installed = RegisteredInstallation(options.owner);
    options.update = static_cast<bool>(installed);
    if (installed) {
        options.root = installed.root;
        options.desktop = fs::is_regular_file(UserShortcuts(options).desktop);
    }
    return installed;
}
std::wstring UpgradeSummary(const Record& installed, const std::wstring& target) {
    auto version = installed.version.empty() ? Text("Installer_UnknownVersion") : installed.version;
    return version + L" → " + target;
}
static void Set(HKEY key, const wchar_t* name, const std::wstring& value) {
    Check(RegSetValueExW(key, name, 0, REG_SZ, reinterpret_cast<const BYTE*>(value.c_str()), static_cast<DWORD>((value.size() + 1) * sizeof(wchar_t))) == ERROR_SUCCESS, "RegSetValueEx");
}
static void Number(HKEY key, const wchar_t* name, DWORD value) {
    Check(RegSetValueExW(key, name, 0, REG_DWORD, reinterpret_cast<const BYTE*>(&value), sizeof(value)) == ERROR_SUCCESS, "RegSetValueEx");
}
constexpr auto RecoveryKey = L"Software\\EricSoft\\EricWorkHub.Setup";
std::wstring PendingRoot(const std::wstring& owner) {
    HKEY hive;
    auto path = UserPath(owner, RecoveryKey, hive);
    Key key;
    auto result = RegOpenKeyExW(hive, path.c_str(), 0, KEY_QUERY_VALUE, &key.value);
    if (result == ERROR_FILE_NOT_FOUND || result == ERROR_PATH_NOT_FOUND) return {};
    Check(result == ERROR_SUCCESS, "OpenSetupRecovery");
    return Get(key.value, L"PendingRoot");
}
void SetPendingRoot(const std::wstring& owner, const std::wstring& root) {
    HKEY hive;
    auto path = UserPath(owner, RecoveryKey, hive);
    Key key;
    Check(RegCreateKeyExW(hive, path.c_str(), 0, nullptr, 0, KEY_SET_VALUE, nullptr, &key.value, nullptr) == ERROR_SUCCESS, "OpenSetupRecovery");
    if (root.empty()) {
        auto result = RegDeleteValueW(key.value, L"PendingRoot");
        Check(result == ERROR_SUCCESS || result == ERROR_FILE_NOT_FOUND, "ClearSetupRecovery");
    } else Set(key.value, L"PendingRoot", root);
    Check(RegFlushKey(key.value) == ERROR_SUCCESS, "FlushSetupRecovery");
}
void WriteRegistration(const Record& record) {
    HKEY hive;
    auto path = UserPath(record.owner, UninstallKey, hive);
    Key key;
    Check(RegCreateKeyExW(hive, path.c_str(), 0, nullptr, 0, KEY_WRITE, nullptr, &key.value, nullptr) == ERROR_SUCCESS, "RegCreateKeyEx");
    auto executable = (fs::path(record.root) / L"EricWorkHub.exe").wstring();
    auto uninstall = Quote((fs::path(record.root) / L"Uninstall.exe").wstring());
    Set(key.value, L"InstallId", record.id);
    Set(key.value, L"OwnerSid", record.owner);
    Set(key.value, L"InstallLocation", record.root);
    Set(key.value, L"DisplayName", Product);
    Set(key.value, L"DisplayVersion", record.version);
    Set(key.value, L"Publisher", L"EricSoft");
    Set(key.value, L"DisplayIcon", Quote(executable) + L",0");
    Set(key.value, L"UninstallString", uninstall);
    Set(key.value, L"InstallDate", record.date);
    Number(key.value, L"EstimatedSize", record.size);
    Number(key.value, L"NoModify", 1);
    Number(key.value, L"NoRepair", 1);
    Set(key.value, L"DesktopShortcut", record.desktop);
    Set(key.value, L"StartMenuShortcut", record.menu);
    Key app;
    path = UserPath(record.owner, AppPathKey, hive);
    Check(RegCreateKeyExW(hive, path.c_str(), 0, nullptr, 0, KEY_WRITE, nullptr, &app.value, nullptr) == ERROR_SUCCESS, "RegCreateKeyEx");
    Set(app.value, nullptr, executable);
    Check(RegFlushKey(app.value) == ERROR_SUCCESS, "FlushInstallRegistration");
}
static void DeleteRegistration(const Record& record) {
    HKEY hive;
    auto path = UserPath(record.owner, UninstallKey, hive);
    auto removed = RegDeleteTreeW(hive, path.c_str());
    Check(removed == ERROR_SUCCESS || removed == ERROR_FILE_NOT_FOUND || removed == ERROR_PATH_NOT_FOUND, "RegDeleteTree");
    path = UserPath(record.owner, AppPathKey, hive);
    Key app;
    if (RegOpenKeyExW(hive, path.c_str(), 0, KEY_READ, &app.value) == ERROR_SUCCESS && Same(Get(app.value, nullptr), fs::path(record.root) / L"EricWorkHub.exe")) {
        RegCloseKey(app.value); app.value = nullptr;
        Check(RegDeleteTreeW(hive, path.c_str()) == ERROR_SUCCESS, "RegDeleteTree");
    }
    Check(RegFlushKey(hive) == ERROR_SUCCESS, "FlushInstallRegistration");
}
void RemoveRegistration(const Record& record) {
    auto existing = ReadRegistration(record.owner);
    if (!existing || existing.id != record.id || !Same(existing.root, record.root)) throw std::runtime_error("INSTALL_ID_MISMATCH");
    DeleteRegistration(record);
}
void RestoreRegistration(const Record& before, const Record& operation) {
    HKEY hive;
    auto path = UserPath(operation.owner, UninstallKey, hive);
    {
        Key key;
        auto result = RegOpenKeyExW(hive, path.c_str(), 0, KEY_QUERY_VALUE, &key.value);
        if (result == ERROR_SUCCESS) {
            auto id = Get(key.value, L"InstallId"), owner = Get(key.value, L"OwnerSid"), root = Get(key.value, L"InstallLocation");
            if ((!id.empty() && id != operation.id) || (!owner.empty() && owner != operation.owner)
                || (!root.empty() && !Same(root, operation.root))) throw std::runtime_error("INSTALL_ID_MISMATCH");
        } else Check(result == ERROR_FILE_NOT_FOUND || result == ERROR_PATH_NOT_FOUND, "ReadInstallRegistration");
    }
    if (before) WriteRegistration(before);
    else DeleteRegistration(operation);
}
void RemoveSettings(const std::wstring& owner) {
    HKEY hive;
    auto path = UserPath(owner, SettingsKey, hive);
    auto result = RegDeleteTreeW(hive, path.c_str());
    if (result != ERROR_SUCCESS && result != ERROR_FILE_NOT_FOUND && result != ERROR_PATH_NOT_FOUND)
        throw std::runtime_error("RemoveSettings (" + std::to_string(result) + ")");
    Check(RegFlushKey(hive) == ERROR_SUCCESS, "FlushRemovedSettings");
}
void Shortcut(const std::wstring& executable, const std::wstring& destination) {
    IShellLinkW* raw = nullptr;
    Check(SUCCEEDED(CoCreateInstance(CLSID_ShellLink, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&raw))), "CoCreateInstance");
    std::unique_ptr<IShellLinkW, void(*)(IShellLinkW*)> link(raw, [](auto p) { p->Release(); });
    Check(SUCCEEDED(link->SetPath(executable.c_str())), "SetPath");
    Check(SUCCEEDED(link->SetWorkingDirectory(fs::path(executable).parent_path().c_str())), "SetWorkingDirectory");
    Check(SUCCEEDED(link->SetDescription(Product)), "SetDescription");
    IPropertyStore* properties = nullptr;
    Check(SUCCEEDED(link->QueryInterface(IID_PPV_ARGS(&properties))), "IPropertyStore");
    std::unique_ptr<IPropertyStore, void(*)(IPropertyStore*)> store(properties, [](auto p) { p->Release(); });
    PROPVARIANT identifier{};
    Check(SUCCEEDED(InitPropVariantFromString(L"EricSoft.EricWorkHub", &identifier)), "InitPropVariant");
    HRESULT result = store->SetValue(PKEY_AppUserModel_ID, identifier);
    PropVariantClear(&identifier);
    Check(SUCCEEDED(result) && SUCCEEDED(store->Commit()), "SetAppId");
    IPersistFile* persisted = nullptr;
    Check(SUCCEEDED(link->QueryInterface(IID_PPV_ARGS(&persisted))), "IPersistFile");
    std::unique_ptr<IPersistFile, void(*)(IPersistFile*)> file(persisted, [](auto p) { p->Release(); });
    fs::create_directories(fs::path(destination).parent_path());
    auto temporary = destination + L"." + Guid() + L".lnk";
    try {
        Check(SUCCEEDED(file->Save(temporary.c_str(), TRUE)), "SaveShortcut");
        Check(MoveFileExW(temporary.c_str(), destination.c_str(), MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH) != 0, "MoveShortcut");
    } catch (...) { DeleteFileW(temporary.c_str()); throw; }
}
bool ShortcutTargets(const std::wstring& destination, const std::wstring& executable) {
    try {
        IShellLinkW* raw = nullptr;
        Check(SUCCEEDED(CoCreateInstance(CLSID_ShellLink, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&raw))), "CoCreateInstance");
        std::unique_ptr<IShellLinkW, void(*)(IShellLinkW*)> link(raw, [](auto p) { p->Release(); });
        IPersistFile* persisted = nullptr;
        Check(SUCCEEDED(link->QueryInterface(IID_PPV_ARGS(&persisted))), "IPersistFile");
        std::unique_ptr<IPersistFile, void(*)(IPersistFile*)> file(persisted, [](auto p) { p->Release(); });
        Check(SUCCEEDED(file->Load(destination.c_str(), STGM_READ)), "LoadShortcut");
        wchar_t target[32768]{};
        Check(SUCCEEDED(link->GetPath(target, 32768, nullptr, SLGP_RAWPATH)), "GetShortcutPath");
        return Same(target, executable);
    } catch (...) { return false; }
}
bool CanWrite(const fs::path& root) {
    auto existing = root;
    while (!fs::exists(existing) && existing != existing.parent_path()) existing = existing.parent_path();
    auto path = existing / (L".ewh-setup-" + Guid());
    Handle probe(CreateFileW(path.c_str(), GENERIC_WRITE | DELETE, 0, nullptr, CREATE_NEW, FILE_ATTRIBUTE_TEMPORARY | FILE_FLAG_DELETE_ON_CLOSE, nullptr));
    return probe.value != INVALID_HANDLE_VALUE;
}
void LaunchWorker(const std::wstring& executable, const std::wstring& arguments) {
    std::wstring command = Quote(executable) + L" " + arguments;
    STARTUPINFOW startup{ sizeof(startup) };
    PROCESS_INFORMATION information{};
    Check(CreateProcessW(executable.c_str(), command.data(), nullptr, nullptr, FALSE, 0, nullptr,
        fs::path(executable).parent_path().c_str(), &startup, &information) != 0, "CreateProcess");
    CloseHandle(information.hThread);
    CloseHandle(information.hProcess);
}
DWORD RunElevated(const std::wstring& executable, const std::wstring& arguments) {
    SHELLEXECUTEINFOW start{ sizeof(start) };
    start.fMask = SEE_MASK_NOCLOSEPROCESS | SEE_MASK_NOASYNC;
    start.lpVerb = L"runas";
    start.lpFile = executable.c_str();
    start.lpParameters = arguments.c_str();
    start.nShow = SW_HIDE;
    if (!ShellExecuteExW(&start)) {
        if (GetLastError() == ERROR_CANCELLED) throw std::runtime_error("INSTALL_CANCELLED");
        Check(false, "ShellExecuteEx");
    }
    Handle child(start.hProcess);
    Check(child.value != nullptr && WaitForSingleObject(child.value, INFINITE) == WAIT_OBJECT_0, "ElevatedOperation");
    DWORD code = 1;
    Check(GetExitCodeProcess(child.value, &code) != 0, "GetExitCodeProcess");
    return code;
}
void CloseApplication(const std::wstring& root) {
    Handle snapshot(CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0));
    Check(snapshot.value != INVALID_HANDLE_VALUE, "ProcessSnapshot");
    PROCESSENTRY32W entry{ sizeof(entry) };
    for (BOOL more = Process32FirstW(snapshot.value, &entry); more; more = Process32NextW(snapshot.value, &entry)) {
        if (_wcsicmp(entry.szExeFile, L"EricWorkHub.exe") != 0) continue;
        Handle process(OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE, FALSE, entry.th32ProcessID));
        if (process.value == nullptr) continue;
        wchar_t executable[32768]{};
        DWORD size = 32768;
        if (!QueryFullProcessImageNameW(process.value, 0, executable, &size) || !Same(executable, fs::path(root) / L"EricWorkHub.exe")) continue;
        EnumWindows([](HWND window, LPARAM id) -> BOOL { DWORD pid = 0; GetWindowThreadProcessId(window, &pid); if (pid == static_cast<DWORD>(id)) PostMessageW(window, WM_CLOSE, 0, 0); return TRUE; }, static_cast<LPARAM>(entry.th32ProcessID));
        if (WaitForSingleObject(process.value, 10000) != WAIT_OBJECT_0) throw std::runtime_error(Utf8(Text("Installer_CloseApplication")));
    }
}
}

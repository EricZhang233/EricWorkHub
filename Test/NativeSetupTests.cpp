#include "../Components/Installer/setup.core/Installation.h"
#include <fstream>
#include <iostream>
#include <string_view>

using namespace setup;

static void Require(bool condition, const char* message) {
    if (!condition) throw std::runtime_error(message);
}
template<class Operation> static void Reject(Operation operation, const char* message) {
    try { operation(); }
    catch (const std::exception&) { return; }
    throw std::runtime_error(message);
}
static fs::path FixtureBase() {
    return fs::temp_directory_path() / L"eric" / L"ericworkhub" / L"setup tests";
}
static std::wstring FixtureKey(const std::wstring& id) {
    return L"Software\\EricSoft\\EricWorkHub.Test." + id;
}
static Options FixtureOptions(const fs::path& fixture) {
    Options options;
    options.root = (fixture / Product).wstring();
    options.owner = Sid();
    options.shortcuts = std::make_shared<ShortcutLocations>(ShortcutLocations{
        (fixture / L"desktop.lnk").wstring(), (fixture / L"menu.lnk").wstring()});
    return options;
}
static std::vector<unsigned char> TestUninstaller() {
    std::ifstream stub(Self(), std::ios::binary);
    return {std::istreambuf_iterator<char>(stub), {}};
}
static void CrashAt(const fs::path& package, const fs::path& fixture, const std::wstring& checkpoint) {
    auto self = Self();
    auto arguments = Quote(self) + L" --crash " + Quote(package.wstring()) + L" "
        + Quote(fixture.filename().wstring()) + L" " + Quote(checkpoint);
    STARTUPINFOW start{sizeof(start)};
    PROCESS_INFORMATION child{};
    Require(CreateProcessW(self.c_str(), arguments.data(), nullptr, nullptr, FALSE, CREATE_NO_WINDOW,
        nullptr, nullptr, &start, &child) != 0, "cannot start crash fixture");
    Handle process(child.hProcess), thread(child.hThread);
    if (WaitForSingleObject(process.value, 30000) != WAIT_OBJECT_0) {
        TerminateProcess(process.value, 1);
        throw std::runtime_error("crash fixture timed out");
    }
    DWORD result = 0;
    Require(GetExitCodeProcess(process.value, &result) && result == 77, "fixture missed the requested interruption point");
}
static void CrashFixture(const fs::path& package, const std::wstring& id, const std::wstring& checkpoint) {
    Require(id.size() == 32 && id.find_first_not_of(L"0123456789abcdefABCDEF") == std::wstring::npos, "invalid crash fixture id");
    auto fixture = FixtureBase() / id;
    Key sandbox;
    auto key = FixtureKey(id);
    Require(RegOpenKeyExW(HKEY_CURRENT_USER, key.c_str(), 0, KEY_ALL_ACCESS, &sandbox.value) == ERROR_SUCCESS, "crash fixture registry missing");
    Require(RegOverridePredefKey(HKEY_CURRENT_USER, sandbox.value) == ERROR_SUCCESS, "cannot isolate crash fixture registry");
    auto options = FixtureOptions(fixture);
    options.checkpoint = [&](const std::string& current) {
        if (current == Utf8(checkpoint)) Require(TerminateProcess(GetCurrentProcess(), 77) != 0, "cannot interrupt fixture");
    };
    try {
        if (checkpoint.starts_with(L"uninstall-")) Uninstall(options);
        else {
            options.update = options.quiet = static_cast<bool>(ReadRegistration(options.owner));
            Install(options, package.wstring(), TestUninstaller(), L"3.0.0");
        }
    } catch (...) {
        RegOverridePredefKey(HKEY_CURRENT_USER, nullptr);
        throw;
    }
    RegOverridePredefKey(HKEY_CURRENT_USER, nullptr);
}
static void Exercise(const fs::path& package, const fs::path& fixtures) {
    auto root = fixtures / Product;
    auto desktop = fixtures / L"desktop.lnk";
    auto menu = fixtures / L"menu.lnk";
    auto app = root / L"EricWorkHub.exe";
    auto options = FixtureOptions(fixtures);
    options.keepSettings = true;
    auto uninstaller = TestUninstaller();

    Install(options, package.wstring(), uninstaller, L"1.0.0");
    auto initial = Find(root.wstring(), options.owner);
    Require(initial && initial.version == L"1.0.0" && fs::exists(root / Manifest), "fresh registration or manifest missing");
    Require(!fs::exists(desktop) && ShortcutTargets(menu.wstring(), app.wstring()), "default shortcuts are incorrect");
    Require(!fs::exists(root / L"EricWorkHub.Update.exe"), "the updater must not be a loose installed file");
    {
        Key settings;
        Require(RegCreateKeyExW(HKEY_CURRENT_USER, SettingsKey, 0, nullptr, 0, KEY_WRITE, nullptr, &settings.value, nullptr)
            == ERROR_SUCCESS, "cannot create isolated preferences");
        DWORD marker = 1;
        Require(RegSetValueExW(settings.value, L"Fixture", 0, REG_DWORD, reinterpret_cast<const BYTE*>(&marker), sizeof(marker))
            == ERROR_SUCCESS, "cannot write isolated preferences");
    }
    auto hasSettings = [] {
        DWORD marker = 0, bytes = sizeof(marker);
        return RegGetValueW(HKEY_CURRENT_USER, SettingsKey, L"Fixture", RRF_RT_REG_DWORD, nullptr, &marker, &bytes) == ERROR_SUCCESS && marker == 1;
    };
    Uninstall(options);
    Require(!fs::exists(root) && !fs::exists(menu) && !ReadRegistration(options.owner) && hasSettings(), "uninstall did not honor keep settings");

    options.desktop = true;
    Install(options, package.wstring(), uninstaller, L"1.0.0");
    initial = Find(root.wstring(), options.owner);
    Require(ShortcutTargets(desktop.wstring(), app.wstring()), "selected desktop shortcut missing");
    std::ofstream(root / L"user-data.txt") << "keep";
    std::ofstream(root / L"EricWorkHub.Update.exe") << "old helper";
    auto previousFiles = ReadLines(root / Manifest);
    previousFiles.push_back(L"EricWorkHub.Update.exe");
    WriteLines(root / Manifest, previousFiles);
    options.quiet = options.update = true;
    Install(options, package.wstring(), uninstaller, L"2.0.0");
    auto upgraded = Find(root.wstring(), options.owner);
    Require(upgraded.id == initial.id && upgraded.version == L"2.0.0", "upgrade changed installation identity");
    Require(ShortcutTargets(desktop.wstring(), app.wstring()) && fs::exists(root / L"user-data.txt"), "upgrade discarded shortcut or unowned file");
    Require(!fs::exists(root / L"EricWorkHub.Update.exe"), "upgrade left the old standalone updater installed");
    Reject([&] { Install(options, package.wstring(), uninstaller, L"2.0.0"); }, "same-version upgrade accepted");
    Reject([&] { Install(options, package.wstring(), uninstaller, L"1.0.0"); }, "downgrade accepted");
    options.reinstall = true;
    Reject([&] { Install(options, package.wstring(), uninstaller, L"3.0.0"); }, "different-version reinstall accepted");
    Install(options, package.wstring(), uninstaller, L"2.0.0");
    Require(Find(root.wstring(), options.owner).id == initial.id, "reinstall changed installation identity");

    options.keepSettings = false;
    options.checkpoint = [](const std::string& stage) {
        if (stage == "uninstall-registration-removed") throw std::runtime_error("fixture rollback");
    };
    Reject([&] { Uninstall(options); }, "uninstall rollback injection did not fail");
    Require(Find(root.wstring(), options.owner).id == initial.id && ShortcutTargets(menu.wstring(), app.wstring())
        && ShortcutTargets(desktop.wstring(), app.wstring()) && hasSettings(), "uninstall rollback did not restore all state");
    options.checkpoint = {};
    auto oldFile = root / L"prior-owned.bin";
    std::ofstream(oldFile) << "previous content";
    auto manifest = ReadLines(root / Manifest);
    manifest.push_back(oldFile.filename().wstring());
    WriteLines(root / Manifest, manifest);
    auto installedFilesRestored = [&] {
        return fs::is_regular_file(app) && fs::is_regular_file(root / L"Uninstall.exe")
            && ShortcutTargets(desktop.wstring(), app.wstring()) && ShortcutTargets(menu.wstring(), app.wstring());
    };
    {
        auto legacy = root / L"._uninstall_backup";
        auto record = Find(root.wstring(), options.owner);
        fs::create_directories(legacy / L"files");
        WriteLines(legacy / L"registration", {record.root, record.id, record.owner, record.version, record.date,
            record.desktop, record.menu, std::to_wstring(record.size)});
        WriteLines(legacy / L"files.list", {L"EricWorkHub.exe", L"Uninstall.exe", Manifest});
        for (const auto& name : { L"EricWorkHub.exe", L"Uninstall.exe", Manifest })
            fs::rename(root / name, legacy / L"files" / name);
        fs::rename(desktop, legacy / L"shortcut-0.lnk");
        fs::rename(menu, legacy / L"shortcut-1.lnk");
        RemoveRegistration(record);
        Require(!RecoverPendingTransaction(options) && Find(root.wstring(), options.owner).version == L"2.0.0"
            && installedFilesRestored() && hasSettings() && !fs::exists(legacy),
            "an uninstall interrupted by the previous installer format was not recovered");
    }
    CrashAt(package, fixtures, L"install-registration-written");
    Require(ReadRegistration(options.owner).version == L"3.0.0" && !fs::exists(oldFile), "upgrade fixture did not reach its failure window");
    Require(!RecoverPendingTransaction(options) && Find(root.wstring(), options.owner).version == L"2.0.0"
        && fs::exists(oldFile) && installedFilesRestored(), "interrupted upgrade did not restore files, shortcuts and registration");
    CrashAt(package, fixtures, L"install-committed");
    Require(!RecoverPendingTransaction(options) && Find(root.wstring(), options.owner).version == L"3.0.0"
        && !fs::exists(oldFile) && installedFilesRestored(), "setup rolled back a committed upgrade");

    CrashAt(package, fixtures, L"uninstall-files-staged");
    Require(!fs::exists(app) && fs::exists(root / L"Uninstall.exe") && !PendingRoot(options.owner).empty(),
        "an interrupted uninstall lost its retry entry");
    Require(!RecoverPendingTransaction(options) && installedFilesRestored() && hasSettings(),
        "uninstall retry did not restore the old installation");
    CrashAt(package, fixtures, L"uninstall-registration-removed");
    Require(!ReadRegistration(options.owner) && PendingRoot(options.owner) == root.wstring(),
        "recovery could not discover an unregistered custom directory");
    Install(options, package.wstring(), uninstaller, L"3.0.0");
    Require(Find(root.wstring(), options.owner).id == initial.id && installedFilesRestored() && hasSettings(),
        "setup retry did not recover the interrupted uninstall");
    CrashAt(package, fixtures, L"uninstall-committed");
    Require(RecoverPendingTransaction(options) && PendingRoot(options.owner).empty(),
        "committed uninstall did not finish disk and settings cleanup");
    Require(fs::exists(root / L"user-data.txt") && !fs::exists(app) && !ReadRegistration(options.owner)
        && !fs::exists(root / L"Uninstall.exe") && !fs::exists(desktop) && !fs::exists(menu) && !hasSettings(),
        "uninstall removed unowned files or left settings, registration or shortcuts");
    CrashAt(package, fixtures, L"install-registration-written");
    Require(ReadRegistration(options.owner) && fs::exists(menu), "fresh install did not reach registration");
    Require(!RecoverPendingTransaction(options) && !ReadRegistration(options.owner) && !fs::exists(app)
        && !fs::exists(menu) && fs::exists(root / L"user-data.txt") && PendingRoot(options.owner).empty(),
        "interrupted fresh install did not clean its new files, shortcut and registration");
}
int wmain(int argc, wchar_t* argv[]) {
    bool crash = argc == 5 && std::wstring_view(argv[1]) == L"--crash";
    if (argc != 2 && !crash) return 2;
    std::wstring keyPath;
    fs::path fixtures;
    HRESULT initialized = CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
    int result = 1;
    try {
        Require(SUCCEEDED(initialized), "cannot initialize COM");
        if (crash) {
            CrashFixture(argv[2], argv[3], argv[4]);
            CoUninitialize();
            return 3;
        }
        auto id = Guid();
        keyPath = FixtureKey(id);
        fixtures = FixtureBase() / id;
        fs::create_directories(fixtures);
        Key sandbox;
        Require(RegCreateKeyExW(HKEY_CURRENT_USER, keyPath.c_str(), 0, nullptr, 0, KEY_ALL_ACCESS, nullptr, &sandbox.value, nullptr)
            == ERROR_SUCCESS, "cannot create test registry");
        Require(RegOverridePredefKey(HKEY_CURRENT_USER, sandbox.value) == ERROR_SUCCESS, "cannot isolate test registry");
        try { Exercise(fs::absolute(argv[1]), fixtures); }
        catch (...) { RegOverridePredefKey(HKEY_CURRENT_USER, nullptr); throw; }
        RegOverridePredefKey(HKEY_CURRENT_USER, nullptr);
        std::cout << "PASS native installer lifecycle, legacy backup migration and six abrupt interruption cases\n";
        result = 0;
    } catch (const std::exception& error) { std::cerr << error.what() << '\n'; }
    if (!keyPath.empty()) RegDeleteTreeW(HKEY_CURRENT_USER, keyPath.c_str());
    if (!fixtures.empty()) fs::remove_all(fixtures);
    if (SUCCEEDED(initialized)) CoUninitialize();
    return result;
}

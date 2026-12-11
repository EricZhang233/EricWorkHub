#include "Installation.h"
#include <bcrypt.h>
#include <set>
#include <algorithm>

namespace setup {
static std::vector<unsigned char> Hash(const fs::path& path) {
    Handle input(CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, FILE_FLAG_SEQUENTIAL_SCAN, nullptr));
    Check(input.value != INVALID_HANDLE_VALUE, "OpenUninstaller");
    BCRYPT_ALG_HANDLE algorithm = nullptr;
    Check(BCryptOpenAlgorithmProvider(&algorithm, BCRYPT_SHA256_ALGORITHM, nullptr, 0) == 0, "SHA256Provider");
    BCRYPT_HASH_HANDLE hash = nullptr;
    try {
        Check(BCryptCreateHash(algorithm, &hash, nullptr, 0, nullptr, 0, 0) == 0, "SHA256Create");
        unsigned char buffer[65536]{};
        DWORD read = 0;
        do {
            Check(ReadFile(input.value, buffer, sizeof(buffer), &read, nullptr) != 0, "ReadUninstaller");
            if (read) Check(BCryptHashData(hash, buffer, read, 0) == 0, "SHA256Data");
        } while (read);
        std::vector<unsigned char> result(32);
        Check(BCryptFinishHash(hash, result.data(), static_cast<ULONG>(result.size()), 0) == 0, "SHA256Finish");
        BCryptDestroyHash(hash);
        BCryptCloseAlgorithmProvider(algorithm, 0);
        return result;
    } catch (...) {
        if (hash) BCryptDestroyHash(hash);
        BCryptCloseAlgorithmProvider(algorithm, 0);
        throw;
    }
}
bool PrepareUninstallWorker(const Options& options) {
    auto record = Find(options.root, options.owner);
    if (!record && !HasPendingTransaction(options)) throw std::runtime_error("INSTALL_REGISTRATION_MISMATCH");
    auto installed = Owned(options.root, L"Uninstall.exe");
    bool atInstalledPath = _wcsicmp(Self().c_str(), installed.c_str()) == 0;
    if (options.worker) {
        if (atInstalledPath) throw std::runtime_error("UNINSTALL_WORKER_MUST_BE_TEMPORARY");
        if (options.parent) {
            Handle parent(OpenProcess(SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION, FALSE, options.parent));
            if (parent.value != nullptr) {
                wchar_t path[32768]{};
                DWORD count = 32768;
                Check(QueryFullProcessImageNameW(parent.value, 0, path, &count) != 0 && _wcsicmp(path, installed.c_str()) == 0, "UninstallParentIdentity");
                Check(WaitForSingleObject(parent.value, 15000) == WAIT_OBJECT_0, "UninstallParentExit");
            }
        }
        if (Hash(installed) != Hash(Self())) throw std::runtime_error("UNINSTALLER_IDENTITY_MISMATCH");
        return true;
    }
    if (!atInstalledPath) throw std::runtime_error("UNINSTALLER_LOCATION_MISMATCH");
    wchar_t temporary[32768]{};
    Check(GetTempPathW(32768, temporary) > 0, "GetTempPath");
    auto folder = fs::path(temporary) / L"eric" / L"ericworkhub" / L"uninstall" / Guid();
    fs::create_directories(folder);
    auto worker = folder / L"Uninstall.exe";
    Check(CopyFileW(installed.c_str(), worker.c_str(), TRUE) != 0, "CopyUninstallWorker");
    try {
        LaunchWorker(worker.wstring(), L"--worker --parent " + std::to_wstring(GetCurrentProcessId()));
    } catch (...) {
        fs::remove(worker);
        fs::remove(folder);
        throw;
    }
    Log(L"Uninstall handed off to temporary worker");
    return false;
}
void Uninstall(const Options& requested) {
    Options options = requested;
    options.root = ValidateRoot(options.root);
    auto root = fs::path(options.root);
    CheckCancelled(options);
    if (!CanWrite(root)) {
        if (options.stage || IsUserAnAdmin()) throw std::runtime_error(Utf8(Text("Installer_DirectoryNotWritable")));
        auto arguments = L"--worker --stage --quiet --directory " + Quote(options.root) + L" --owner-sid " + Quote(options.owner);
        if (options.keepSettings) arguments += L" --keep-settings";
        if (!options.cancelFile.empty()) arguments += L" --cancel-file " + Quote(options.cancelFile);
        auto result = RunElevated(Self(), arguments);
        if (result != 0) { CheckCancelled(options); throw std::runtime_error(Utf8(Text("Installer_Failed"))); }
        return;
    }
    OwnerLease owner(options.owner);
    std::set<fs::path> directories;
    {
        DirectoryLease lease(root);
        CloseApplication(options.root);
        if (RecoverTransactions(options)) return;
        auto record = Find(options.root, options.owner);
        if (!record) throw std::runtime_error("INSTALL_REGISTRATION_MISMATCH");
        if (Hash(Owned(root, L"Uninstall.exe")) != Hash(Self())) throw std::runtime_error("UNINSTALLER_IDENTITY_MISMATCH");
        auto files = ReadLines(Owned(root, Manifest));
        for (const auto& name : files) {
            auto path = Owned(root, name);
            auto top = fs::path(name).begin()->wstring();
            if (top.starts_with(L"._") || _wcsicmp(top.c_str(), L"Uninstall.exe") == 0)
                throw std::runtime_error("UNINSTALL_INVALID_MANIFEST");
            for (auto directory = path.parent_path(); directory != root; directory = directory.parent_path()) directories.insert(directory);
        }
        files.push_back(Manifest);
        auto executable = (root / L"EricWorkHub.exe").wstring();
        auto locations = UserShortcuts(options);
        std::vector<std::wstring> shortcuts;
        for (const auto& [registered, expected] : {std::pair{record.desktop, locations.desktop}, std::pair{record.menu, locations.menu}}) {
            if (!registered.empty() && _wcsicmp(registered.c_str(), expected.c_str()) == 0 && ShortcutTargets(registered, executable))
                shortcuts.push_back(registered);
        }
        Log(L"Uninstall start root=" + options.root + L" id=" + record.id);
        ApplyTransaction(options, record, record, files, shortcuts, true, [&] {
            for (const auto& name : files) {
                CheckCancelled(options);
                auto path = Owned(root, name);
                if (fs::is_regular_file(path)) fs::remove(path);
            }
            for (const auto& shortcut : shortcuts) {
                CheckCancelled(options);
                if (ShortcutTargets(shortcut, executable))
                    Check(DeleteFileW(shortcut.c_str()) != 0, "DeleteShortcut");
            }
            if (options.checkpoint) options.checkpoint("uninstall-files-staged");
            CheckCancelled(options);
            RemoveRegistration(record);
            if (options.checkpoint) options.checkpoint("uninstall-registration-removed");
        });
    }
    std::vector<fs::path> sorted(directories.begin(), directories.end());
    std::sort(sorted.begin(), sorted.end(), [](const auto& a, const auto& b) { return a.wstring().size() > b.wstring().size(); });
    for (const auto& directory : sorted) if (fs::is_directory(directory) && fs::is_empty(directory)) fs::remove(directory);
    if (fs::is_empty(root)) fs::remove(root);
    Log(options.keepSettings ? L"Uninstall complete; settings retained" : L"Uninstall complete; settings removed");
}
}

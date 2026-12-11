#include "Installation.h"
#include "miniz.h"
#include <shlobj.h>
#include <set>
#include <algorithm>
#include <limits>

namespace setup {
struct CaseLess { bool operator()(const std::wstring& a, const std::wstring& b) const { return _wcsicmp(a.c_str(), b.c_str()) < 0; } };
struct RootCleanup {
    fs::path root;
    bool created;
    ~RootCleanup() {
        try {
            if (!created || !fs::exists(root)) return;
            std::vector<fs::path> directories;
            for (const auto& entry : fs::recursive_directory_iterator(root)) if (entry.is_directory()) { Owned(root, fs::relative(entry.path(), root).wstring()); directories.push_back(entry.path()); }
            std::sort(directories.begin(), directories.end(), [](const auto& a, const auto& b) { return a.wstring().size() > b.wstring().size(); });
            for (const auto& directory : directories) if (fs::is_empty(directory)) fs::remove(directory);
            if (fs::is_empty(root)) fs::remove(root);
        } catch (...) {}
    }
};
static fs::path PayloadPath(const fs::path& root, const std::wstring& relative) {
    auto path = Owned(root, relative);
    auto top = fs::path(relative).begin()->wstring();
    if (top.rfind(L"._", 0) == 0 || _wcsicmp(top.c_str(), L"Uninstall.exe") == 0) throw std::runtime_error("RESERVED_INSTALL_PATH");
    return path;
}
struct Archive {
    Handle file;
    mz_zip_archive zip{};
    explicit Archive(const std::wstring& path) : file(CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr)) {
        Check(file.value != INVALID_HANDLE_VALUE, "OpenPackage");
        LARGE_INTEGER size{};
        Check(GetFileSizeEx(file.value, &size) != 0, "GetPackageSize");
        zip.m_pIO_opaque = file.value;
        zip.m_pRead = [](void* handle, mz_uint64 offset, void* buffer, size_t count) -> size_t {
            if (count > MAXDWORD) return 0;
            LARGE_INTEGER position{}; position.QuadPart = static_cast<LONGLONG>(offset);
            DWORD read = 0;
            if (!SetFilePointerEx(handle, position, nullptr, FILE_BEGIN) || !ReadFile(handle, buffer, static_cast<DWORD>(count), &read, nullptr)) return 0;
            return read;
        };
        Check(mz_zip_reader_init(&zip, static_cast<mz_uint64>(size.QuadPart), 0) != 0, "OpenZip");
    }
    ~Archive() { mz_zip_reader_end(&zip); }
};
static std::vector<std::wstring> Extract(const Options& options, const std::wstring& package, const fs::path& staging) {
    Archive archive(package);
    std::vector<std::wstring> files;
    std::set<std::wstring, CaseLess> names;
    mz_uint count = mz_zip_reader_get_num_files(&archive.zip);
    if (count > 100000) throw std::runtime_error("ZIP_TOO_MANY_FILES");
    mz_uint64 total = 0;
    for (mz_uint i = 0; i < count; ++i) {
        CheckCancelled(options);
        mz_zip_archive_file_stat stat{};
        Check(mz_zip_reader_file_stat(&archive.zip, i, &stat) != 0, "ZipFileStat");
        if (stat.m_is_directory) continue;
        if (stat.m_is_encrypted || (stat.m_method != 0 && stat.m_method != 8) || ((stat.m_external_attr >> 16) & 0170000) == 0120000) throw std::runtime_error("ZIP_UNSUPPORTED_ENTRY");
        auto length = mz_zip_reader_get_filename(&archive.zip, i, nullptr, 0);
        if (!length || length > 32768) throw std::runtime_error("ZIP_INVALID_FILENAME");
        std::string name(length, 0);
        Check(mz_zip_reader_get_filename(&archive.zip, i, name.data(), length) == length, "ZipFileName");
        name.pop_back();
        auto relative = Wide(name);
        std::replace(relative.begin(), relative.end(), L'/', L'\\');
        auto target = PayloadPath(staging, relative);
        relative = fs::relative(target, staging).wstring();
        if (!names.insert(relative).second) throw std::runtime_error("ZIP_DUPLICATE_ENTRY");
        total += stat.m_uncomp_size;
        if (stat.m_uncomp_size > 4ull * 1024 * 1024 * 1024 || total > 8ull * 1024 * 1024 * 1024) throw std::runtime_error("ZIP_TOO_LARGE");
        fs::create_directories(target.parent_path());
        Handle output(CreateFileW(target.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr));
        Check(output.value != INVALID_HANDLE_VALUE, "CreatePayloadFile");
        struct Output { HANDLE file; const Options* options; } context{output.value, &options};
        auto write = [](void* opaque, mz_uint64 offset, const void* buffer, size_t bytes) -> size_t {
            auto state = static_cast<Output*>(opaque);
            if ((state->options->cancellation && state->options->cancellation->load())
                || (!state->options->cancelFile.empty() && GetFileAttributesW(state->options->cancelFile.c_str()) != INVALID_FILE_ATTRIBUTES)) return 0;
            HANDLE handle = state->file;
            if (bytes > MAXDWORD) return 0;
            LARGE_INTEGER position{}; position.QuadPart = static_cast<LONGLONG>(offset);
            DWORD written = 0;
            if (!SetFilePointerEx(handle, position, nullptr, FILE_BEGIN) || !WriteFile(handle, buffer, static_cast<DWORD>(bytes), &written, nullptr)) return 0;
            return written;
        };
        auto extracted = mz_zip_reader_extract_to_callback(&archive.zip, i, write, &context, 0);
        CheckCancelled(options);
        Check(extracted != 0, "ExtractPayloadCRC");
        Check(FlushFileBuffers(output.value) != 0, "FlushPayload");
        files.push_back(relative);
    }
    if (!names.contains(L"EricWorkHub.exe")) throw std::runtime_error("PACKAGE_MISSING_MAIN");
    return files;
}
static Record NewRegistration(const Options& options, const Record& previous, const fs::path& staging,
    const std::vector<std::wstring>& files, const std::wstring& version) {
    Record record = previous;
    record.root = options.root;
    record.owner = options.owner;
    if (!record) {
        record.id = Guid();
        SYSTEMTIME date{};
        GetLocalTime(&date);
        wchar_t value[9]{};
        swprintf_s(value, L"%04u%02u%02u", date.wYear, date.wMonth, date.wDay);
        record.date = value;
    }
    auto locations = UserShortcuts(options);
    auto executable = (fs::path(options.root) / L"EricWorkHub.exe").wstring();
    record.menu = locations.menu;
    bool desktop = options.update ? ShortcutTargets(locations.desktop, executable) : options.desktop;
    record.desktop = desktop ? locations.desktop : L"";
    record.version = version;
    unsigned long long size = 0;
    for (const auto& name : files) size += fs::file_size(Owned(staging, name));
    record.size = static_cast<DWORD>(std::min<unsigned long long>(size / 1024, MAXDWORD));
    return record;
}
void Install(const Options& requested, const std::wstring& package, const std::vector<unsigned char>& uninstaller, const std::wstring& version) {
    Options options = requested;
    options.root = options.update || options.stage ? ValidateRoot(options.root) : Destination(options.root);
    auto root = options.root;
    CheckCancelled(options);
    if (!CanWrite(root)) {
        if (options.stage || IsUserAnAdmin()) throw std::runtime_error(Utf8(Text("Installer_DirectoryNotWritable")));
        auto arguments = L"--quiet --stage --directory " + Quote(root) + L" --owner-sid " + Quote(options.owner);
        if (options.update) arguments += options.reinstall ? L" --reinstall" : L" --update";
        if (options.desktop) arguments += L" --desktop";
        if (!options.cancelFile.empty()) arguments += L" --cancel-file " + Quote(options.cancelFile);
        auto result = RunElevated(package, arguments);
        if (result != 0) { CheckCancelled(options); throw std::runtime_error(Utf8(Text("Installer_Failed"))); }
        return;
    }
    Log(L"Install start root=" + root + L" owner=" + options.owner);
    RootCleanup cleanup{root, !fs::exists(root)};
    OwnerLease owner(options.owner);
    fs::create_directories(root);
    DirectoryLease lease(root);
    if (HasPendingTransaction(options)) CloseApplication(root);
    RecoverTransactions(options);
    auto registered = ReadRegistration(options.owner);
    if (registered && _wcsicmp(registered.root.c_str(), root.c_str()) != 0) throw std::runtime_error("INSTALL_REGISTRATION_MISMATCH");
    if (options.update && !Find(root, options.owner)) throw std::runtime_error("INSTALL_REGISTRATION_MISMATCH");
    if (registered) {
        int order = CompareVersions(registered.version, version);
        if (order > 0) throw std::runtime_error(Utf8(Text("Installer_Downgrade")));
        if (options.quiet && (options.reinstall ? order != 0 : order != -1)) throw std::runtime_error("INSTALL_VERSION_MISMATCH");
    }
    CloseApplication(root);
    auto staging = Owned(root, L"._install_staging");
    RemoveSetupTree(root, staging);
    fs::create_directory(staging);
    try {
        if (!registered && fs::exists(fs::path(root) / L"EricWorkHub.exe") && !fs::exists(fs::path(root) / Manifest))
            throw std::runtime_error(Utf8(Text("Installer_Legacy")));
        auto incoming = Extract(options, package, staging);
        std::vector<std::wstring> previousFiles;
        if (fs::exists(fs::path(root) / Manifest)) previousFiles = ReadLines(fs::path(root) / Manifest);
        for (const auto& relative : previousFiles) PayloadPath(root, relative);
        std::set<std::wstring, CaseLess> owned(previousFiles.begin(), previousFiles.end());
        for (const auto& relative : incoming) {
            if (fs::exists(PayloadPath(root, relative)) && !owned.contains(relative))
                throw std::runtime_error(Utf8(Text("Installer_DirectoryOccupied")));
        }
        if (!registered && fs::exists(fs::path(root) / L"Uninstall.exe")) throw std::runtime_error("INSTALL_REGISTRATION_MISMATCH");
        if (uninstaller.size() < 2 || uninstaller.size() > MAXDWORD || uninstaller[0] != 'M' || uninstaller[1] != 'Z')
            throw std::runtime_error("INVALID_UNINSTALLER_RESOURCE");
        {
            Handle output(CreateFileW((staging / L"Uninstall.exe").c_str(), GENERIC_WRITE, 0, nullptr, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr));
            DWORD bytes = 0;
            Check(output.value != INVALID_HANDLE_VALUE
                && WriteFile(output.value, uninstaller.data(), static_cast<DWORD>(uninstaller.size()), &bytes, nullptr) != 0
                && bytes == uninstaller.size() && FlushFileBuffers(output.value) != 0, "WriteUninstaller");
        }
        WriteLines(staging / Manifest, incoming);
        incoming.push_back(L"Uninstall.exe");
        incoming.push_back(Manifest);
        std::set<std::wstring, CaseLess> incomingNames(incoming.begin(), incoming.end());
        owned.insert(incomingNames.begin(), incomingNames.end());
        std::vector<std::wstring> affected(owned.begin(), owned.end());
        auto record = NewRegistration(options, registered, staging, incoming, version);
        auto executable = (fs::path(root) / L"EricWorkHub.exe").wstring();
        std::vector<std::wstring> shortcuts{record.desktop, record.menu};
        bool removeDesktop = !options.update && !registered.desktop.empty() && record.desktop.empty()
            && ShortcutTargets(registered.desktop, executable);
        if (removeDesktop) shortcuts.push_back(registered.desktop);
        ApplyTransaction(options, registered, record, affected, shortcuts, false, [&] {
            for (const auto& relative : previousFiles) {
                CheckCancelled(options);
                if (!incomingNames.contains(relative)) fs::remove(PayloadPath(root, relative));
            }
            for (const auto& relative : incoming) {
                CheckCancelled(options);
                auto target = Owned(root, relative);
                fs::create_directories(target.parent_path());
                Check(MoveFileExW((staging / relative).c_str(), target.c_str(), MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH) != 0, "InstallPayloadFile");
            }
            if (options.checkpoint) options.checkpoint("install-files-replaced");
            if (!record.desktop.empty()) Shortcut(executable, record.desktop);
            Shortcut(executable, record.menu);
            if (removeDesktop) fs::remove(registered.desktop);
            CheckCancelled(options);
            WriteRegistration(record);
            if (options.checkpoint) options.checkpoint("install-registration-written");
        });
    } catch (...) {
        RemoveSetupTree(root, staging);
        Log(L"Installation stopped");
        throw;
    }
    RemoveSetupTree(root, staging);
    Log(L"Installation complete version=" + version);
}
}

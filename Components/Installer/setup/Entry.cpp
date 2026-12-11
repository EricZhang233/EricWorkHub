#include "../setup.core/Installation.h"
#include <iostream>

int WINAPI wWinMain(HINSTANCE, HINSTANCE, PWSTR, int) {
    HRESULT initialized = CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
    bool quiet = false;
    try {
        setup::Check(SUCCEEDED(initialized), "CoInitializeEx");
#ifdef EWH_UNINSTALL
        auto options = setup::Parse(quiet, true);
#else
        auto options = setup::Parse(quiet, false);
#endif
        if (options.help) {
            AttachConsole(ATTACH_PARENT_PROCESS);
#ifdef EWH_UNINSTALL
            std::cout << setup::Utf8(setup::Text("Installer_UninstallHelp")) << std::endl;
#else
            std::cout << setup::Utf8(setup::Text("Installer_Help")) << std::endl;
#endif
            CoUninitialize();
            return 0;
        }
        auto current = setup::ReadRegistration(options.owner);
        if (options.root.empty()) {
            auto pending = setup::PendingRoot(options.owner);
            options.root = !pending.empty() ? pending : current ? current.root : setup::DefaultRoot();
        }
        options.root = setup::ValidateRoot(options.root);
        int result = 0;
#ifdef EWH_UNINSTALL
        if (setup::PrepareUninstallWorker(options)) {
            if (!setup::RecoverPendingTransaction(options) && !options.recover) {
                if (options.stage) setup::Uninstall(options);
                else result = setup::Window(options, setup::Uninstall, true);
            }
        }
#else
        if (!setup::SupportedSystem()) throw std::runtime_error(setup::Utf8(setup::Text("Installer_OperatingSystem")));
        if (setup::LegacyInstallation(options.owner)) throw std::runtime_error(setup::Utf8(setup::Text("Installer_Legacy")));
        setup::RecoverPendingTransaction(options);
        auto install = [](const setup::Options& selected) { setup::Install(selected, setup::Self(), setup::Resource(102), EWH_VERSION); };
        if (options.recover) result = 0;
        else if (quiet) {
            if (options.reinstall) options.update = true;
            install(options);
        } else result = setup::Window(options, install, false);
#endif
        CoUninitialize();
        return result;
    } catch (const std::exception& error) {
        auto message = setup::Wide(error.what());
        setup::Log(message);
        if (!quiet) MessageBoxW(nullptr, (setup::Text("Installer_Failed") + L"\n" + message).c_str(), setup::Product, MB_OK | MB_ICONERROR);
        if (SUCCEEDED(initialized)) CoUninitialize();
        return 1;
    }
}

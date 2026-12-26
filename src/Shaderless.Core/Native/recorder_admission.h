// Who may record (docs/offline-eac-session.md, 5.6). No Windows calls here, so it is also tested natively:
// the caller provides the folder's ini values, the environment, what exists beside the exe and what is loaded.
#pragma once
#include <string>

static const wchar_t* const kAntiCheat[] = {L"EasyAntiCheat", L"EasyAntiCheat_EOS", L"start_protected_game.exe", L"BattlEye", L"BEService.exe",
    L"BEService_x64.exe", L"BEClient_x64.dll", L"BEClient.dll", L"GameGuard", L"XIGNCODE", L"nProtect", L"EAAntiCheat.Installer.exe",
    L"mhypbase.dll", L"vgk.sys", L"PunkBuster", L"DenuvoAC", L"denuvo-anti-cheat.sys"};
// what an offline session tolerates beside the exe: the launcher and folders of the EasyAntiCheat that was not started
static const wchar_t* const kOfflineTolerated[] = {L"EasyAntiCheat", L"EasyAntiCheat_EOS", L"start_protected_game.exe"};
static const wchar_t* const kAntiCheatClients[] = {L"EasyAntiCheat_x64.dll", L"EasyAntiCheat_EOS.dll", L"BEClient_x64.dll", L"BEClient.dll"};

// ini(section, key, file) -> value, "" when missing; env(name) -> value, "" when missing or too long;
// beside(name) / loaded(name) -> bool. Returns why nothing is recorded, or nullptr; offline tells which mode armed it.
template <class Ini, class Env, class Beside, class Loaded>
static const char* admission_refusal(Ini ini, Env env, Beside beside, Loaded loaded, bool& offline) {
    const char* why = nullptr;
    std::wstring v = ini(L"shaderless", L"armed", L"shaderless.armed");
    offline = v == L"offline-eac";
    if (offline) {
        // exact equality with a non-empty nonce: a session file left behind authorizes no other launch
        std::wstring nonce = ini(L"shaderless", L"session", L"shaderless.armed");
        if (nonce.empty() || env(L"SHADERLESS_OFFLINE_SESSION") != nonce) why = "offline session not authorized for this launch";
    } else {
        if (v != L"1") v = ini(L"scskiller", L"armed", L"shaderless.armed");
        if (v != L"1") v = ini(L"scskiller", L"armed", L"scskiller.armed");
        if (v != L"1") why = "not armed";
    }
    for (auto m : kAntiCheat) {
        bool tolerated = false;
        for (auto t : kOfflineTolerated) tolerated = tolerated || (offline && std::wstring(m) == t);
        if (!why && !tolerated && beside(m)) why = "anti-cheat next to the exe";
    }
    for (auto m : kAntiCheatClients)
        if (!why && loaded(m)) why = "anti-cheat client loaded";
    return why;
}

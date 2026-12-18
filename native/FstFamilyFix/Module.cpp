#include "Filter.h"
#include <windows.h>
#include <tlhelp32.h>
#include <wincrypt.h>
#include <detours.h>
#include <atomic>
#include <filesystem>
#include <fstream>
#include <map>
#include <memory>
#include <mutex>
#include <sstream>
#include <string>
#include <thread>
#include <chrono>
#include <cstring>
#include <stdexcept>

namespace {
using Send = bool(*)(void*, int, uint8_t*, uint32_t);
using Receive = void*(*)(void*, void*);
Send originalSend = nullptr;
Receive originalReceive = nullptr;
std::atomic<bool> started{false}, enabled{false}, fault{false};
std::atomic<uint64_t> sends{0}, receives{0};
std::atomic<unsigned> layout{0};
std::atomic<std::shared_ptr<const FamilyFix::Targets>> targets{std::make_shared<const FamilyFix::Targets>()};
std::mutex probeMutex, storageMutex;
std::vector<std::unique_ptr<FamilyFix::Bytes>> storage;
size_t storedBytes = 0;
thread_local bool inHook = false;

bool Memory(const void* pointer, size_t size, bool write = false) {
    auto address = reinterpret_cast<uintptr_t>(pointer);
    if (address < 65536 || size > 1024*1024 || address + size < address) return false;
    auto end = address + size;
    while (address < end) {
        MEMORY_BASIC_INFORMATION info{};
        if (!VirtualQuery(reinterpret_cast<void*>(address),&info,sizeof(info)) || info.State != MEM_COMMIT || (info.Protect & (PAGE_GUARD|PAGE_NOACCESS))) return false;
        if (!(info.Protect & (PAGE_READONLY|PAGE_READWRITE|PAGE_WRITECOPY|PAGE_EXECUTE_READ|PAGE_EXECUTE_READWRITE|PAGE_EXECUTE_WRITECOPY))) return false;
        if (write && !(info.Protect & (PAGE_READWRITE|PAGE_WRITECOPY|PAGE_EXECUTE_READWRITE|PAGE_EXECUTE_WRITECOPY))) return false;
        auto next = reinterpret_cast<uintptr_t>(info.BaseAddress)+info.RegionSize;
        if (next <= address) return false;
        address = next;
    }
    return true;
}
std::string HashFile(const std::filesystem::path& path) {
    HCRYPTPROV provider = 0; HCRYPTHASH hash = 0;
    if (!CryptAcquireContextW(&provider,nullptr,nullptr,PROV_RSA_AES,CRYPT_VERIFYCONTEXT)) return {};
    std::string result;
    if (CryptCreateHash(provider,CALG_SHA_256,0,0,&hash)) {
        std::ifstream input(path,std::ios::binary); char buffer[65536];
        while (input) { input.read(buffer,sizeof(buffer)); if (input.gcount() && !CryptHashData(hash,reinterpret_cast<BYTE*>(buffer),DWORD(input.gcount()),0)) { CryptDestroyHash(hash); CryptReleaseContext(provider,0); return {}; } }
        BYTE digest[32]; DWORD length = sizeof(digest);
        if (input.eof() && CryptGetHashParam(hash,HP_HASHVAL,digest,&length,0)) {
            const char* hex = "0123456789abcdef";
            for (BYTE b : digest) { result += hex[b >> 4]; result += hex[b & 15]; }
        }
        CryptDestroyHash(hash);
    }
    CryptReleaseContext(provider,0); return result;
}
struct Config {
    bool enabled = false;
    std::string session, hash, sendSignature, receiveSignature;
    uint32_t sendRva = 0, receiveRva = 0, imageSize = 0, timestamp = 0;
    FamilyFix::Targets targets;
};
Config Read(const std::filesystem::path& path) {
    std::ifstream input(path); std::string line; std::map<std::string,std::string> values; size_t total = 0;
    if (!input) throw std::runtime_error("control-missing");
    while (std::getline(input,line)) {
        total += line.size(); if (total > 256*1024) throw std::runtime_error("control-too-large");
        auto eq = line.find('='); if (eq == std::string::npos || !values.emplace(line.substr(0,eq),line.substr(eq+1)).second) throw std::runtime_error("invalid-control");
    }
    if (values["format"] != "1" || values["session"].size() != 32 || (values["enabled"] != "0" && values["enabled"] != "1")) throw std::runtime_error("invalid-control");
    Config c; c.session = values["session"]; c.enabled = values["enabled"] == "1"; c.hash = values["hash"];
    auto number = [&](const char* key) { size_t end = 0; auto value = std::stoull(values.at(key),&end,16); if (end != values.at(key).size() || value > 0xffffffff) throw std::runtime_error("invalid-number"); return uint32_t(value); };
    c.sendRva = number("send"); c.receiveRva = number("receive"); c.imageSize = number("image"); c.timestamp = number("timestamp");
    c.sendSignature = values["send_sig"]; c.receiveSignature = values["receive_sig"];
    std::istringstream ids(values["targets"]); std::string id;
    while (std::getline(ids,id,',')) {
        size_t end = 0; auto value = std::stoull(id,&end);
        if (end != id.size() || value == 0 || value > 0xffffff || value == 480 || c.targets.size() >= 10000) throw std::runtime_error("invalid-target");
        c.targets.insert(uint32_t(value));
    }
    return c;
}
bool Signature(std::span<const uint8_t> disk, std::string signature) {
    std::istringstream tokens(signature); std::string token; size_t index = 0;
    while (tokens >> token) {
        if (index >= disk.size() || index >= 64) return false;
        if (token != "??" && token != "?") {
            size_t end = 0; auto value = std::stoul(token,&end,16);
            if (token.size() != 2 || end != 2 || value > 255 || disk[index] != value) return false;
        }
        ++index;
    }
    return index >= 5;
}
uint8_t* Resolve(HMODULE module, const Config& c, uint32_t rva, const std::string& signature, const std::filesystem::path& path) {
    auto base = reinterpret_cast<uint8_t*>(module);
    if (!Memory(base,sizeof(IMAGE_DOS_HEADER))) return nullptr;
    auto dos = reinterpret_cast<IMAGE_DOS_HEADER*>(base);
    if (dos->e_magic != IMAGE_DOS_SIGNATURE || dos->e_lfanew < 0 || dos->e_lfanew > 1024*1024 || !Memory(base+dos->e_lfanew,sizeof(IMAGE_NT_HEADERS64))) return nullptr;
    auto nt = reinterpret_cast<IMAGE_NT_HEADERS64*>(base+dos->e_lfanew);
    if (nt->Signature != IMAGE_NT_SIGNATURE || nt->OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR64_MAGIC || nt->FileHeader.TimeDateStamp != c.timestamp || nt->OptionalHeader.SizeOfImage != c.imageSize || rva == 0 || rva > c.imageSize || c.imageSize-rva < 64) return nullptr;
    std::ifstream input(path,std::ios::binary|std::ios::ate); auto size = input.tellg();
    if (size <= 0 || size > 128*1024*1024) return nullptr;
    FamilyFix::Bytes disk(static_cast<size_t>(size)); input.seekg(0); input.read(reinterpret_cast<char*>(disk.data()),disk.size());
    size_t sections = size_t(dos->e_lfanew)+offsetof(IMAGE_NT_HEADERS64,OptionalHeader)+nt->FileHeader.SizeOfOptionalHeader;
    if (nt->FileHeader.NumberOfSections > 96 || sections+size_t(nt->FileHeader.NumberOfSections)*sizeof(IMAGE_SECTION_HEADER) > disk.size()) return nullptr;
    bool matched = false;
    for (unsigned i=0;i<nt->FileHeader.NumberOfSections;++i) {
        IMAGE_SECTION_HEADER section{}; std::memcpy(&section,disk.data()+sections+i*sizeof(section),sizeof(section));
        if (rva >= section.VirtualAddress && uint64_t(rva)+64 <= uint64_t(section.VirtualAddress)+section.SizeOfRawData) {
            uint64_t offset = uint64_t(section.PointerToRawData)+rva-section.VirtualAddress;
            if (offset+64 <= disk.size() && (section.Characteristics & IMAGE_SCN_MEM_EXECUTE)) matched = Signature(std::span<const uint8_t>(disk).subspan(size_t(offset),64),signature);
        }
    }
    if (!matched || !Memory(base+rva,64)) return nullptr;
    if (Signature({base+rva,64},signature)) return base+rva;
    // DetourCodeFromPointer deliberately does not follow a normal x64 E9 detour.
    // Inspect only jump stubs to identify an existing hook's owner; attach to the
    // original entry below so Detours preserves the complete existing chain.
    auto code = base+rva;
    for (unsigned hop=0;hop<8;++hop) {
        if (!Memory(code,16)) return nullptr;
        if (code[0] == 0xe9) { int32_t delta; std::memcpy(&delta,code+1,4); code += 5+delta; }
        else if (code[0] == 0xeb) code += 2+static_cast<int8_t>(code[1]);
        else if (code[0] == 0xff && code[1] == 0x25) {
            int32_t delta; std::memcpy(&delta,code+2,4); auto slot = code+6+delta;
            if (!Memory(slot,8)) return nullptr;
            std::memcpy(&code,slot,8);
        } else return nullptr;
        HMODULE owner = nullptr;
        if (GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS|GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,reinterpret_cast<LPCWSTR>(code),&owner)) {
            wchar_t ownerPath[32768]{}; GetModuleFileNameW(owner,ownerPath,32768);
            if (_wcsicmp(std::filesystem::path(ownerPath).filename().c_str(),L"OpenSteamTool.dll") != 0 || _wcsicmp(std::filesystem::path(ownerPath).parent_path().c_str(),path.parent_path().c_str()) != 0) return nullptr;
            return base+rva;
        }
    }
    return nullptr;
}
unsigned PacketLayout(void* packet) {
    auto known = layout.load(); if (known) return known == 0xffffffff ? 0 : known;
    std::lock_guard lock(probeMutex);
    static unsigned previous = 0, attempts = 0;
    unsigned winner = 0, count = 0;
    for (unsigned offset : {8u,16u}) {
        auto p = reinterpret_cast<uint8_t*>(packet)+offset;
        if (!Memory(p,16)) continue;
        uint8_t* data = nullptr; uint32_t size = 0; int refs = 0;
        std::memcpy(&data,p,8); std::memcpy(&size,p+8,4); std::memcpy(&refs,p+12,4);
        if (refs < 1 || refs > 4096 || size < 8 || size > 1024*1024 || !Memory(data,size) || !FamilyFix::ValidFrame({data,size})) continue;
        winner = offset; ++count;
    }
    if (count == 1) { if (previous == winner) { layout.store(winner); return winner; } previous = winner; }
    else previous = 0;
    if (++attempts >= 512) { layout.store(0xffffffff); fault.store(true); }
    return 0;
}
bool SendHook(void* self,int opcode,uint8_t* data,uint32_t size) {
    if (inHook || !enabled.load() || opcode != 2 || !Memory(data,size)) return originalSend(self,opcode,data,size);
    inHook = true;
    try {
        auto selected = targets.load();
        auto result = FamilyFix::Filter({data,size},FamilyFix::Direction::Send,*selected);
        if (result.suppress) { ++sends; inHook = false; return true; }
        if (result.changed) {
            uint8_t* buffer = nullptr; uint32_t length = uint32_t(result.bytes.size());
            { std::lock_guard lock(storageMutex);
              // Keep buffers alive for the process lifetime: Steam's asynchronous send must never receive a dangling pointer.
              if (storedBytes+length <= 8*1024*1024) { auto bytes = std::make_unique<FamilyFix::Bytes>(std::move(result.bytes)); buffer = bytes->data(); storedBytes += length; storage.push_back(std::move(bytes)); }
            }
            if (buffer) { ++sends; bool answer = originalSend(self,opcode,buffer,length); inHook = false; return answer; }
            fault.store(true); enabled.store(false);
        }
    } catch (...) { fault.store(true); enabled.store(false); }
    bool answer = originalSend(self,opcode,data,size); inHook = false; return answer;
}
void* ReceiveHook(void* self,void* packet) {
    if (inHook || !enabled.load() || !packet) return originalReceive(self,packet);
    inHook = true;
    try {
        if (unsigned offset = PacketLayout(packet)) {
            auto field = reinterpret_cast<uint8_t*>(packet)+offset;
            uint8_t* data = nullptr; uint32_t size = 0; std::memcpy(&data,field,8); std::memcpy(&size,field+8,4);
            if (size <= 1024*1024 && Memory(data,size)) {
                auto result = FamilyFix::Filter({data,size},FamilyFix::Direction::Receive,*targets.load());
                if (result.changed && result.bytes.size() <= size && Memory(data,result.bytes.size(),true) && Memory(field+8,4,true)) {
                    // Shrink in the original allocation; never replace the packet pointer or its reference-count fields.
                    std::memcpy(data,result.bytes.data(),result.bytes.size()); size = uint32_t(result.bytes.size()); std::memcpy(field+8,&size,4); ++receives;
                }
            }
        }
    } catch (...) { fault.store(true); enabled.store(false); }
    void* answer = originalReceive(self,packet); inHook = false; return answer;
}
bool Install(uint8_t* send,uint8_t* receive) {
    originalSend = reinterpret_cast<Send>(send); originalReceive = reinterpret_cast<Receive>(receive);
    if (DetourTransactionBegin() != NO_ERROR) return false;
    std::vector<HANDLE> threads;
    HANDLE snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD,0);
    bool ok = snapshot != INVALID_HANDLE_VALUE;
    THREADENTRY32 item{}; item.dwSize = sizeof(item);
    if (ok && !Thread32First(snapshot,&item)) ok = false;
    if (ok) do {
        if (item.th32OwnerProcessID != GetCurrentProcessId() || item.th32ThreadID == GetCurrentThreadId()) continue;
        HANDLE thread = OpenThread(THREAD_SUSPEND_RESUME|THREAD_GET_CONTEXT|THREAD_SET_CONTEXT|THREAD_QUERY_INFORMATION,FALSE,item.th32ThreadID);
        if (!thread) { if (GetLastError() != ERROR_INVALID_PARAMETER) ok = false; continue; }
        threads.push_back(thread); if (DetourUpdateThread(thread) != NO_ERROR) ok = false;
    } while (Thread32Next(snapshot,&item));
    if (snapshot != INVALID_HANDLE_VALUE) CloseHandle(snapshot);
    if (ok) ok = DetourAttach(reinterpret_cast<PVOID*>(&originalSend),reinterpret_cast<PVOID>(SendHook)) == NO_ERROR && DetourAttach(reinterpret_cast<PVOID*>(&originalReceive),reinterpret_cast<PVOID>(ReceiveHook)) == NO_ERROR;
    LONG result = ok ? DetourTransactionCommit() : DetourTransactionAbort();
    for (auto handle : threads) CloseHandle(handle);
    return ok && result == NO_ERROR;
}
void Status(const std::filesystem::path& control,const std::string& session,const std::string& state) {
    auto path = control.parent_path()/(L"status-"+std::to_wstring(GetCurrentProcessId())+L".txt");
    auto temp = path; temp += L".tmp";
    { std::ofstream file(temp,std::ios::trunc); file << "format=1\nsession=" << session << "\nstate=" << state << "\nsends=" << sends.load() << "\nreceives=" << receives.load() << "\n"; }
    MoveFileExW(temp.c_str(),path.c_str(),MOVEFILE_REPLACE_EXISTING);
}
void Worker(std::filesystem::path control) {
    bool attached = false; std::string session, attachedHash;
    for (;;) {
        try {
            auto config = Read(control); session = config.session;
            targets.store(std::make_shared<const FamilyFix::Targets>(config.targets));
            bool fresh = std::filesystem::file_time_type::clock::now()-std::filesystem::last_write_time(control) < std::chrono::seconds(15);
            if (!fresh) { enabled.store(false); Status(control,session,"disabled:fst-not-running"); Sleep(1000); continue; }
            if (!config.enabled) { enabled.store(false); Status(control,session,"disabled"); }
            else if (fault.load()) { enabled.store(false); Status(control,session,"error:filter-disabled-until-restart"); }
            else if (attached && config.hash != attachedHash) { enabled.store(false); Status(control,session,"restart-required:steamclient-changed"); Sleep(1000); continue; }
            else if (!attached) {
                auto module = GetModuleHandleW(L"steamclient64.dll");
                if (!module) Status(control,session,"waiting-steamclient");
                else if (config.hash.size() != 64 || !config.sendRva || !config.receiveRva) Status(control,session,"unsupported:metadata-missing");
                else {
                    wchar_t path[32768]{}; GetModuleFileNameW(module,path,32768);
                    if (HashFile(path) != config.hash) Status(control,session,"unsupported:steamclient-changed");
                    else {
                        auto send = Resolve(module,config,config.sendRva,config.sendSignature,path);
                        auto receive = Resolve(module,config,config.receiveRva,config.receiveSignature,path);
                        if (!send || !receive) Status(control,session,"unsupported:hook-validation-failed");
                        else if (!(attached = Install(send,receive))) Status(control,session,"error:hook-transaction-failed");
                        else attachedHash = config.hash;
                    }
                }
            }
            if (config.enabled && attached && !fault.load()) {
                enabled.store(true);
                Status(control,session,config.targets.empty() ? "idle-no-targets" : layout.load() == 0 ? "waiting-packets" : "active");
            }
        } catch (...) { enabled.store(false); Status(control,session,"error:invalid-control"); }
        Sleep(1000);
    }
}
}
extern "C" __declspec(dllexport) DWORD WINAPI FstFamilyStart(void* argument) {
    if (!argument) return 1;
    try {
        auto path = std::filesystem::path(static_cast<const wchar_t*>(argument));
        HMODULE self = nullptr;
        if (!path.is_absolute() || !GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS|GET_MODULE_HANDLE_EX_FLAG_PIN,reinterpret_cast<LPCWSTR>(&FstFamilyStart),&self)) return 2;
        if (started.exchange(true)) return 0;
        std::thread([path] { Worker(path); }).detach(); return 0;
    } catch (...) { started.store(false); return 3; }
}
BOOL WINAPI DllMain(HINSTANCE,DWORD,LPVOID) { return TRUE; }

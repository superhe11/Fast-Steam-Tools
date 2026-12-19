#pragma once
#include <windows.h>
#include <detours.h>
#include <array>
#include <cstdint>
#include <cstring>
#include <span>

namespace FamilyFix {
// Capture the exact entry and any existing jump-chain memory before preparing a
// transaction. Fixed-size storage keeps validation allocation-free while threads
// are suspended. ReadProcessMemory fails safely if a competing hook freed a stub.
class HookSnapshot {
    struct Region {
        const void* address = nullptr;
        size_t length = 0;
        std::array<uint8_t, 64> bytes{};
    };
    std::array<Region, 18> regions{};
    size_t count = 0;
public:
    std::span<const uint8_t> Read(const void* address, size_t length) {
        if (count == regions.size() || !length || length > regions[0].bytes.size()) return {};
        auto& region = regions[count];
        SIZE_T read = 0;
        if (!ReadProcessMemory(GetCurrentProcess(),address,region.bytes.data(),length,&read) || read != length) return {};
        region.address = address;
        region.length = length;
        ++count;
        return {region.bytes.data(),length};
    }
    bool Unchanged() const {
        std::array<uint8_t, 64> bytes{};
        for (size_t i = 0; i < count; ++i) {
            const auto& region = regions[i];
            SIZE_T read = 0;
            if (!ReadProcessMemory(GetCurrentProcess(),region.address,bytes.data(),region.length,&read) ||
                read != region.length || std::memcmp(bytes.data(),region.bytes.data(),region.length) != 0) return false;
        }
        return true;
    }
};

inline uint8_t* JumpTarget(uint8_t* code, std::span<const uint8_t> bytes, HookSnapshot& snapshot) {
    if (bytes.size() < 6) return nullptr;
    auto address = reinterpret_cast<uintptr_t>(code);
    int32_t delta = 0;
    if (bytes[0] == 0xe9) {
        std::memcpy(&delta,bytes.data()+1,4);
        return reinterpret_cast<uint8_t*>(address+5+delta);
    }
    if (bytes[0] == 0xeb) return reinterpret_cast<uint8_t*>(address+2+static_cast<int8_t>(bytes[1]));
    if (bytes[0] == 0xff && bytes[1] == 0x25) {
        std::memcpy(&delta,bytes.data()+2,4);
        auto slot = snapshot.Read(reinterpret_cast<void*>(address+6+delta),sizeof(code));
        if (slot.empty()) return nullptr;
        std::memcpy(&code,slot.data(),sizeof(code));
        return code;
    }
    return nullptr;
}

struct HookEntry {
    uint8_t* entry = nullptr;
    PVOID realDetour = nullptr;
    HookSnapshot observed;

    bool Ready(PVOID* original) const { return *original == entry && observed.Unchanged(); }
    bool Prepare(PVOID* original, PVOID hook) {
        if (!Ready(original)) return false;
        PVOID realTarget = nullptr;
        return DetourAttachEx(original,hook,nullptr,&realTarget,&realDetour) == NO_ERROR &&
            realTarget == entry && Ready(original);
    }

    // After commit the entry should lead to our detour. A later uncooperative
    // transaction may replace it, so do not claim that the hook remains active.
    bool RecordInstalled(HookSnapshot& installed) const {
        auto code = entry;
        for (unsigned hop = 0; hop < 8; ++hop) {
            auto bytes = installed.Read(code,16);
            code = JumpTarget(code,bytes,installed);
            if (!code) return false;
            if (code == realDetour) return installed.Unchanged();
        }
        return false;
    }
};
}

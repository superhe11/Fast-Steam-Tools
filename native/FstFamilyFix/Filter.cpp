#include "Filter.h"
#include <cstring>
#include <string_view>

namespace FamilyFix {
namespace {
constexpr size_t MaxFrame = 1024 * 1024;
struct Field { uint32_t id, wire; size_t begin, payload, end, tagEnd; uint64_t value; };
bool Varint(std::span<const uint8_t> s, size_t& pos, uint64_t& value) {
    value = 0;
    for (unsigned shift = 0; shift < 70 && pos < s.size(); shift += 7) {
        uint8_t b = s[pos++];
        if (shift == 63 && b > 1) return false;
        value |= uint64_t(b & 127) << shift;
        if (!(b & 128)) return true;
    }
    return false;
}
bool Parse(std::span<const uint8_t> s, std::vector<Field>& out) {
    size_t pos = 0;
    while (pos < s.size()) {
        if (out.size() >= 16384) return false;
        Field f{}; f.begin = pos;
        uint64_t tag = 0, length = 0;
        if (!Varint(s,pos,tag) || (tag >> 3) == 0 || (tag >> 3) > 0x1fffffff) return false;
        f.id = uint32_t(tag >> 3); f.wire = uint32_t(tag & 7); f.tagEnd = pos; f.payload = pos;
        switch (f.wire) {
        case 0: if (!Varint(s,pos,f.value)) return false; break;
        case 1: if (s.size()-pos < 8) return false; std::memcpy(&f.value,s.data()+pos,8); pos += 8; break;
        case 2: if (!Varint(s,pos,length) || length > s.size()-pos) return false; f.payload = pos; pos += size_t(length); break;
        case 5: if (s.size()-pos < 4) return false; pos += 4; break;
        default: return false; // Groups are not used by these schemas; pass the entire frame through.
        }
        f.end = pos; out.push_back(f);
    }
    return true;
}
void Append(Bytes& out, std::span<const uint8_t> s) { out.insert(out.end(),s.begin(),s.end()); }
void Encode(Bytes& out, uint64_t v) { do { uint8_t b = uint8_t(v & 127); v >>= 7; out.push_back(b | (v ? 128 : 0)); } while (v); }
bool Number(const std::vector<Field>& fields, uint32_t id, uint32_t wire, uint64_t& value) {
    bool found = false;
    for (const auto& f : fields) if (f.id == id && f.wire == wire) { value = f.value; found = true; }
    return found;
}
bool Selected(uint64_t id, const Targets& targets) { return id > 0 && id <= 0xffffff && id != 480 && targets.contains(uint32_t(id)); }
uint32_t Read32(const uint8_t* p) { uint32_t n; std::memcpy(&n,p,4); return n; }
}
bool ValidFrame(std::span<const uint8_t> frame) {
    if (frame.size() < 8 || frame.size() > MaxFrame) return false;
    auto raw = Read32(frame.data()), length = Read32(frame.data()+4);
    if (!(raw & 0x80000000u) || !(raw & 0x7fffffffu) || (raw & 0x7fffffffu) >= 65536 || length > frame.size()-8 || length > 8192) return false;
    std::vector<Field> header; return Parse(frame.subspan(8,length),header);
}
Result Filter(std::span<const uint8_t> frame, Direction direction, const Targets& targets) {
    Result result;
    if (targets.empty() || !ValidFrame(frame)) return result;
    uint32_t message = Read32(frame.data()) & 0x7fffffffu, headerLength = Read32(frame.data()+4);
    auto header = frame.subspan(8,headerLength), body = frame.subspan(8+headerLength);
    std::vector<Field> headerFields; if (!Parse(header,headerFields)) return result;
    uint64_t route = 0;
    if (direction == Direction::Send && message == 7501 && Number(headerFields,3,0,route) && Selected(route,targets)) { result.suppress = true; return result; }
    bool games = direction == Direction::Send && (message == 742 || message == 5410);
    bool stop = direction == Direction::Receive && message == 9406;
    bool locks = false;
    if (direction == Direction::Receive && (message == 146 || message == 147))
        for (const auto& f : headerFields) if (f.id == 12 && f.wire == 2)
            locks = std::string_view(reinterpret_cast<const char*>(header.data()+f.payload),f.end-f.payload) == "FamilyGroupsClient.NotifyRunningApps#1";
    if (!games && !stop && !locks) return result; // In particular, never hide ClientLoggedOff (757).
    std::vector<Field> fields; if (!Parse(body,fields)) return result;
    Bytes output; bool changed = false; size_t remainingStops = 0;
    for (const auto& f : fields) {
        uint32_t repeatedId = games ? 1 : 2;
        if (f.id == repeatedId && f.wire == 2) {
            auto nested = body.subspan(f.payload,f.end-f.payload);
            std::vector<Field> nestedFields; if (!Parse(nested,nestedFields)) return {};
            uint64_t id = 0;
            bool selected = Number(nestedFields,games ? 2 : 1,games ? 1 : 0,id) && Selected(id,targets);
            if (selected && (games || stop)) { changed = true; continue; }
            if (stop) ++remainingStops;
            if (selected && locks) {
                Bytes unlocked;
                for (const auto& n : nestedFields) {
                    if ((n.id == 2 && n.wire == 0 && n.value != 0) || (n.id == 3 && n.wire == 2)) { changed = true; continue; }
                    Append(unlocked,nested.subspan(n.begin,n.end-n.begin));
                }
                Append(output,body.subspan(f.begin,f.tagEnd-f.begin)); Encode(output,unlocked.size()); Append(output,unlocked); continue;
            }
        }
        Append(output,body.subspan(f.begin,f.end-f.begin));
    }
    if (stop && changed && remainingStops == 0) {
        std::vector<Field> kept; if (!Parse(output,kept)) return {};
        Bytes withoutTimer;
        for (const auto& f : kept) if (!(f.id == 1 && f.wire == 0)) Append(withoutTimer,std::span<const uint8_t>(output).subspan(f.begin,f.end-f.begin));
        output = std::move(withoutTimer);
    }
    if (changed) { result.changed = true; Append(result.bytes,frame.first(8+headerLength)); Append(result.bytes,output); }
    return result;
}
}

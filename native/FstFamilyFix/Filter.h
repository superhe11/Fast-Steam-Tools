#pragma once
#include <cstdint>
#include <span>
#include <unordered_set>
#include <vector>

namespace FamilyFix {
using Bytes = std::vector<uint8_t>;
using Targets = std::unordered_set<uint32_t>;
enum class Direction { Send, Receive };
struct Result { bool changed = false; bool suppress = false; Bytes bytes; };
// Unsupported/malformed frames are forwarded byte-for-byte. Unknown protobuf fields survive.
Result Filter(std::span<const uint8_t> frame, Direction direction, const Targets& targets);
bool ValidFrame(std::span<const uint8_t> frame);
}

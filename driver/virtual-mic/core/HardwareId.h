// SPDX-License-Identifier: MS-PL
#pragma once

namespace hwmic {

// The first REG_MULTI_SZ entry is UTF-16LE. Only ASCII hardware IDs are
// supported. Compare the terminator too, without reading the next entry.
constexpr const char* HardwareIds[] = {
    "ROOT\\HwSoundMixVirtualMic",
    "ROOT\\HwSoundMixVirtualMic2"
};

inline unsigned char upperAscii(unsigned char c)
{
    return c >= 'a' && c <= 'z' ? static_cast<unsigned char>(c - 'a' + 'A') : c;
}

inline int slotIndex(const void* data, unsigned long bytes)
{
    if (!data || !bytes || bytes % 2) return -1;
    const auto id = static_cast<const unsigned char*>(data);
    int index = 0;
    for (const auto expected : HardwareIds) {
        for (unsigned long i = 0; i < bytes / 2; ++i) {
            if (id[2 * i + 1] || upperAscii(id[2 * i]) != upperAscii(static_cast<unsigned char>(expected[i]))) break;
            if (!expected[i]) return index;
        }
        ++index;
    }
    return -1;
}

} // namespace hwmic

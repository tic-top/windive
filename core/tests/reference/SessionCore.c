#define SKYDIVE_SESSION_IMPLEMENTATION
#include "include/SkydiveCore.h"

int skydive_batch(int initialized, uint64_t previous, uint64_t current) {
    if (!initialized) return 1;
    if (current <= previous) return 0;
    return current - previous == 1 ? 1 : -1;
}

int skydive_fresh(int64_t latest, int64_t interrupted, int64_t stamp, int64_t now) {
    if (stamp == 0) return latest == 0 && interrupted == 0;
    return stamp > 0 && stamp >= latest && stamp > interrupted && stamp <= now;
}

static int write_sei(uint8_t *output, const uint8_t *identifier, const uint8_t *payload, int length) {
    const uint8_t header[] = {0, 0, 0, 1, 6, 5, (uint8_t)(16 + length),
                              0x76, 0x8b, 0xb5, 0x8b, 0x6d, 0x65, 0x47, 0x3f, 0xa6, 0x8d};
    int offset = 0;
    for (int index = 0; index < (int)sizeof(header); ++index) output[offset++] = header[index];
    for (int index = 0; index < 6; ++index) output[offset++] = identifier[index];
    int zeros = 0;
    for (int index = 0; index < length; ++index) {
        uint8_t byte = payload[index];
        if (zeros == 2 && byte <= 3) {
            output[offset++] = 3;
            zeros = 0;
        }
        output[offset++] = byte;
        zeros = byte == 0 ? zeros + 1 : 0;
    }
    output[offset++] = 0x80;
    return offset;
}

int skydive_frame_prefix(uint8_t *output, int capacity, uint64_t capture,
                         int64_t submitted_us, int64_t display_us, const uint8_t *view, int view_size) {
    if (!output || capacity < 104) return 0;
    const uint8_t timing_id[] = {'S', 'T', 'I', 'M', 'E', 3};
    const uint8_t view_id[] = {'S', 'V', 'I', 'E', 'W', 1};
    uint64_t words[] = {capture, (uint64_t)submitted_us, (uint64_t)display_us};
    uint8_t timing[24];
    for (int index = 0; index < 24; ++index)
        timing[index] = (uint8_t)(words[index / 8] >> (56 - 8 * (index % 8)));
    int count = write_sei(output, timing_id, timing, 24);
    if (view && view_size == 10 && view[0] != 0) count += write_sei(output + count, view_id, view, 10);
    return count;
}

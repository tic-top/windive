#include "tailrtc_internal.h"

typedef int (*PayloadSink)(void *, const uint8_t *, size_t);

typedef struct {
    PayloadSink sink;
    void *context;
    size_t header;
    uint8_t packet[TAILRTC_SLAB_SLOT_SIZE];
} Output;

static uint8_t *acquire(void *context, size_t *capacity) {
    Output *output = context;
    *capacity = sizeof(output->packet);
    return output->packet;
}

static int commit(void *context, size_t length) {
    Output *output = context;
    if (length <= output->header || length > sizeof(output->packet)) return -1;
    return output->sink(output->context, output->packet + output->header, length - output->header);
}

int windive_packetize(const uint8_t *annex_b, size_t length, PayloadSink sink, void *context) {
    tailrtc_rtp_sender_t sender;
    tailrtc_rtp_sender_init(&sender, 0, 0, 1180);
    Output output = {.sink = sink, .context = context, .header = tailrtc_rtp_sender_header_len(&sender)};
    return tailrtc_h264_packetize_frame(&sender, annex_b, length, 0, 0, 0,
                                       NULL, 0, NULL, 0, acquire, commit, &output);
}

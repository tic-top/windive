#pragma once
#include <cstddef>
#include <cstdint>

namespace tv {
inline bool bgraToNv12Bt601(const uint8_t* pixels, size_t stride, size_t width, size_t height, uint8_t* nv12) {
    if (!pixels || !nv12 || width < 2 || height < 2 || (width | height) % 2 || stride < width * 4) return false;
    auto* chroma = nv12 + width * height;
    for (size_t row = 0; row < height; row += 2) {
        for (size_t column = 0; column < width; column += 2) {
            int blue = 0, green = 0, red = 0;
            for (size_t line = row; line < row + 2; ++line) {
                auto* pixel = pixels + line * stride + column * 4;
                for (size_t offset = 0; offset < 2; ++offset, pixel += 4) {
                    blue += pixel[0];
                    green += pixel[1];
                    red += pixel[2];
                    nv12[line * width + column + offset] = uint8_t(16 + ((66 * pixel[2] + 129 * pixel[1] + 25 * pixel[0] + 128) >> 8));
                }
            }
            *chroma++ = uint8_t(128 + ((-38 * red - 74 * green + 112 * blue + 512) >> 10));
            *chroma++ = uint8_t(128 + ((112 * red - 94 * green - 18 * blue + 512) >> 10));
        }
    }
    return true;
}
}

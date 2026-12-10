#include "jbig.h"
#include <stdint.h>

/* Expand the JBIG opacity plane without exposing library-owned memory. */
__declspec(dllexport) int suzu_jbig_decode(unsigned char *data, int length,
    unsigned char *alpha, int width, int height) {
    struct jbg_dec_state state;
    size_t consumed = 0;
    jbg_dec_init(&state);
    jbg_dec_maxsize(&state, width, height);
    int status = jbg_dec_in(&state, data, length, &consumed);
    int ok = status == JBG_EOK && jbg_dec_getwidth(&state) == (unsigned long)width
        && jbg_dec_getheight(&state) == (unsigned long)height && jbg_dec_getplanes(&state) == 1;
    if (ok) {
        unsigned char *bits = jbg_dec_getimage(&state, 0);
        int stride = (width + 7) / 8;
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                alpha[y * width + x] = (bits[y * stride + x / 8] & (128 >> (x % 8))) ? 255 : 0;
    }
    jbg_dec_free(&state);
    return ok ? 0 : status ? status : -1;
}

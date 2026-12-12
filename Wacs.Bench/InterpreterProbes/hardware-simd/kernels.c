/* Two SIMD kernels over fixed buffers, written as plain loops that clang
 * vectorizes with -msimd128:
 *
 *   blend  alpha-blends one RGBA image over another, 8 bits a channel
 *   fir    a 16-tap FIR filter over 4096 single-precision samples
 *
 * run(n) applies both n times and returns a checksum of the two outputs.
 */

#define PIXELS 16384
#define SAMPLES 4096
#define TAPS 16

static unsigned char src[PIXELS * 4];
static unsigned char dst[PIXELS * 4];
static float input[SAMPLES + TAPS];
static float output[SAMPLES];
static float coef[TAPS];

static unsigned seed = 12345;

static unsigned next(void)
{
    seed = seed * 1103515245u + 12345u;
    return (seed >> 8) & 0xffffff;
}

__attribute__((noinline))
static void blend(unsigned alpha)
{
    unsigned inverse = 255 - alpha;
    for (int i = 0; i < PIXELS * 4; i++)
        dst[i] = (unsigned char)((src[i] * alpha + dst[i] * inverse + 127) >> 8);
}

__attribute__((noinline))
static void fir(void)
{
    for (int i = 0; i < SAMPLES; i++)
        output[i] = 0.0f;
    for (int t = 0; t < TAPS; t++) {
        float c = coef[t];
        for (int i = 0; i < SAMPLES; i++)
            output[i] += input[i + t] * c;
    }
}

__attribute__((export_name("run")))
int run(int n)
{
    for (int i = 0; i < PIXELS * 4; i++) {
        src[i] = (unsigned char)next();
        dst[i] = (unsigned char)next();
    }
    for (int i = 0; i < SAMPLES + TAPS; i++)
        input[i] = (float)(next() & 1023) / 512.0f - 1.0f;
    for (int t = 0; t < TAPS; t++)
        coef[t] = (float)(t + 1) / 136.0f;

    unsigned sum = 0;
    for (int k = 0; k < n; k++) {
        blend((unsigned)(k * 37 + 11) & 255);
        fir();
        input[k & (SAMPLES - 1)] = output[(k * 7) & (SAMPLES - 1)] * 0.5f;
    }
    for (int i = 0; i < PIXELS * 4; i++)
        sum = sum * 31 + dst[i];
    for (int i = 0; i < SAMPLES; i++)
        sum = sum * 31 + (unsigned)(int)(output[i] * 1024.0f);
    return (int)sum;
}

/* The entry Wacs.OpProfile looks for: 20 iterations. */
__attribute__((export_name("_start")))
void start(void)
{
    (void)run(20);
}

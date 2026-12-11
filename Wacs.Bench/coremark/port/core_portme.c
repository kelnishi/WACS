/*
Copyright 2018 Embedded Microprocessor Benchmark Consortium (EEMBC)

Licensed under the Apache License, Version 2.0 (the "License");
you may not use this file except in compliance with the License.
You may obtain a copy of the License at

    http://www.apache.org/licenses/LICENSE-2.0

Unless required by applicable law or agreed to in writing, software
distributed under the License is distributed on an "AS IS" BASIS,
WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
See the License for the specific language governing permissions and
limitations under the License.

Derived from barebones/core_portme.c in https://github.com/eembc/coremark
(original author: Shay Gal-on). Changed for a freestanding WebAssembly build.

Two builds share this file:

  COREMARK_WASI     A WASI preview 1 command. Exports _start, reads the time
                    from clock_time_get and prints the report with fd_write.
  COREMARK_MINIMAL  One import, env.clock_ms () -> i32, and one export,
                    run () -> f32, which returns iterations per second. The
                    report is not printed.
*/
#include "coremark.h"
#include <stdarg.h>

#if VALIDATION_RUN
volatile ee_s32 seed1_volatile = 0x3415;
volatile ee_s32 seed2_volatile = 0x3415;
volatile ee_s32 seed3_volatile = 0x66;
#endif
#if PERFORMANCE_RUN
volatile ee_s32 seed1_volatile = 0x0;
volatile ee_s32 seed2_volatile = 0x0;
volatile ee_s32 seed3_volatile = 0x66;
#endif
#if PROFILE_RUN
volatile ee_s32 seed1_volatile = 0x8;
volatile ee_s32 seed2_volatile = 0x8;
volatile ee_s32 seed3_volatile = 0x8;
#endif
volatile ee_s32 seed4_volatile = ITERATIONS;
volatile ee_s32 seed5_volatile = 0;

ee_u32 default_num_contexts = 1;

/* core_main.c defines it; both entry points below call it. */
int main(void);

/* ---- libc functions the compiler may call ------------------------------ */

void *
memset(void *dst, int c, ee_size_t n)
{
    ee_u8 *d = (ee_u8 *)dst;
    while (n--)
        *d++ = (ee_u8)c;
    return dst;
}

void *
memcpy(void *dst, const void *src, ee_size_t n)
{
    ee_u8 *      d = (ee_u8 *)dst;
    const ee_u8 *s = (const ee_u8 *)src;
    while (n--)
        *d++ = *s++;
    return dst;
}

/* ---- time --------------------------------------------------------------- */

#if defined(COREMARK_WASI)
__attribute__((import_module("wasi_snapshot_preview1"), import_name("clock_time_get")))
extern ee_s32 wasi_clock_time_get(ee_s32 id, unsigned long long precision, unsigned long long *time);
__attribute__((import_module("wasi_snapshot_preview1"), import_name("fd_write")))
extern ee_s32 wasi_fd_write(ee_s32 fd, const void *iovs, ee_s32 iovs_len, ee_u32 *written);

static CORETIMETYPE
now_ms(void)
{
    unsigned long long ns = 0;
    wasi_clock_time_get(1 /* monotonic */, 1000000ull, &ns);
    return (CORETIMETYPE)(ns / 1000000ull);
}
#else
__attribute__((import_module("env"), import_name("clock_ms")))
extern ee_s32 env_clock_ms(void);

static CORETIMETYPE
now_ms(void)
{
    return (CORETIMETYPE)env_clock_ms();
}
#endif

#define EE_TICKS_PER_SEC 1000

static CORETIMETYPE start_time_val, stop_time_val;

void
start_time(void)
{
    start_time_val = now_ms();
}

void
stop_time(void)
{
    stop_time_val = now_ms();
}

CORE_TICKS
get_time(void)
{
    return (CORE_TICKS)(stop_time_val - start_time_val);
}

secs_ret
time_in_secs(CORE_TICKS ticks)
{
    return ((secs_ret)ticks) / (secs_ret)EE_TICKS_PER_SEC;
}

void
portable_init(core_portable *p, int *argc, char *argv[])
{
    (void)argc;
    (void)argv;
    p->portable_id = 1;
}

void
portable_fini(core_portable *p)
{
    p->portable_id = 0;
}

/* ---- output ------------------------------------------------------------- */

#if defined(COREMARK_WASI)

static char   out_buf[512];
static ee_u32 out_len;

static void
out_flush(void)
{
    struct
    {
        const char *base;
        ee_u32      len;
    } iov = { out_buf, out_len };
    ee_u32 written;
    if (out_len)
        wasi_fd_write(1, &iov, 1, &written);
    out_len = 0;
}

static void
out_char(char c)
{
    if (out_len == sizeof(out_buf))
        out_flush();
    out_buf[out_len++] = c;
}

static void
out_uint(unsigned long long v, ee_u32 base, int width, char pad)
{
    char tmp[24];
    int  n = 0;
    do
    {
        ee_u32 d = (ee_u32)(v % base);
        tmp[n++] = (char)(d < 10 ? '0' + d : 'a' + d - 10);
        v /= base;
    } while (v);
    while (width-- > n)
        out_char(pad);
    while (n)
        out_char(tmp[--n]);
}

/* Handles the conversions CoreMark's report uses: %s %c %d %u %x %f, with an
   optional zero flag, width and l length modifier. %f prints six decimals. */
int
ee_printf(const char *fmt, ...)
{
    va_list ap;
    va_start(ap, fmt);
    for (; *fmt; fmt++)
    {
        if (*fmt != '%')
        {
            out_char(*fmt);
            continue;
        }
        char pad   = ' ';
        int  width = 0, is_long = 0;
        fmt++;
        if (*fmt == '0')
        {
            pad = '0';
            fmt++;
        }
        while (*fmt >= '0' && *fmt <= '9')
            width = width * 10 + (*fmt++ - '0');
        while (*fmt == 'l')
        {
            is_long++;
            fmt++;
        }
        switch (*fmt)
        {
            case 's':
            {
                const char *s = va_arg(ap, const char *);
                while (*s)
                    out_char(*s++);
                break;
            }
            case 'c':
                out_char((char)va_arg(ap, int));
                break;
            case 'd':
            {
                long long v = is_long > 1 ? va_arg(ap, long long) : (long long)va_arg(ap, int);
                if (v < 0)
                {
                    out_char('-');
                    v = -v;
                }
                out_uint((unsigned long long)v, 10, width, pad);
                break;
            }
            case 'u':
                out_uint(is_long > 1 ? va_arg(ap, unsigned long long) : (unsigned long long)va_arg(ap, unsigned int),
                         10, width, pad);
                break;
            case 'x':
                out_uint((unsigned long long)va_arg(ap, unsigned int), 16, width, pad);
                break;
            case 'f':
            {
                double v = va_arg(ap, double);
                if (v < 0)
                {
                    out_char('-');
                    v = -v;
                }
                unsigned long long whole = (unsigned long long)v;
                unsigned long long frac  = (unsigned long long)((v - (double)whole) * 1000000.0 + 0.5);
                if (frac >= 1000000ull)
                {
                    whole++;
                    frac -= 1000000ull;
                }
                out_uint(whole, 10, width, pad);
                out_char('.');
                out_uint(frac, 10, 6, '0');
                break;
            }
            default:
                out_char(*fmt);
                break;
        }
    }
    va_end(ap);
    out_flush();
    return 0;
}

__attribute__((export_name("_start"))) void
_start(void)
{
    main();
}

#else /* COREMARK_MINIMAL */

static double iterations_per_sec;

/* The report is dropped, except that the score is kept from the line that
   carries it, so core_main.c stays as published. */
int
ee_printf(const char *fmt, ...)
{
    static const char key[] = "Iterations/Sec";
    int               i     = 0;
    while (key[i] && fmt[i] == key[i])
        i++;
    if (!key[i])
    {
        va_list ap;
        va_start(ap, fmt);
        iterations_per_sec = va_arg(ap, double);
        va_end(ap);
    }
    return 0;
}

__attribute__((export_name("run"))) float
run(void)
{
    iterations_per_sec = 0;
    main();
    return (float)iterations_per_sec;
}

#endif

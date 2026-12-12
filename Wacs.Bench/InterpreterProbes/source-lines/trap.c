/* A module that traps at a known source line, three calls deep.
 *
 *   run(n)  sums scale(i, n - i) for i in [0, n]; the last term divides by zero
 *
 * The line numbers in this file are part of the probe's expected output.
 */

static int table[16];

__attribute__((noinline))
static int scale(int value, int divisor)
{
    int scaled = value * 3;
    return scaled / divisor;            /* line 14: traps when divisor is 0 */
}

__attribute__((noinline))
static int accumulate(int n)
{
    int total = 0;
    for (int i = 0; i <= n; i++) {
        table[i & 15] += i;
        total += scale(table[i & 15], n - i);   /* line 23: the call site */
    }
    return total;
}

__attribute__((export_name("run")))
int run(int n)
{
    return accumulate(n) + 1;           /* line 31: the outer call site */
}

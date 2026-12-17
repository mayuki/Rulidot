// Floating point that x86-64 code does: SSE2 doubles, and the x87 (long double)
#include <stdio.h>
#include <time.h>
static double now(void) { struct timespec t; clock_gettime(CLOCK_MONOTONIC, &t); return t.tv_sec + t.tv_nsec * 1e-9; }
int main(void)
{
    unsigned mxcsr; unsigned short fcw;
    __asm__ volatile("stmxcsr %0" : "=m"(mxcsr));
    __asm__ volatile("fnstcw %0" : "=m"(fcw));
    double t = now();
    volatile double s = 0;
    for (int i = 0; i < 30000000; i++) s += i * 0.5;
    double sse = now() - t;
    t = now();
    volatile long double l = 0;
    for (int i = 0; i < 30000000; i++) l += i * 0.5L;
    double x87 = now() - t;
    t = now();
    volatile long n = 0;
    for (int i = 0; i < 30000000; i++) n += i >> 1;
    double integer = now() - t;
    printf("mxcsr %x fcw %x: doubles %.3f s, long doubles %.3f s, integers %.3f s (%g %Lg %ld)\n", mxcsr, fcw, sse, x87, integer, s, l, n);
    return 0;
}

// String instructions, which run as microcode: rep stosb and rep movsb of a few bytes and of many
#include <stdio.h>
#include <stdlib.h>
#include <time.h>
static double now(void) { struct timespec t; clock_gettime(CLOCK_MONOTONIC, &t); return t.tv_sec + t.tv_nsec * 1e-9; }
static char a[65536], b[65536];
int main(void)
{
    int sizes[] = { 16, 64, 256, 4096, 65536 };
    for (int k = 0; k < 5; k++)
    {
        long n = sizes[k], times = 100000000 / (n + 64);
        double t = now();
        for (long i = 0; i < times; i++) { void *d = a; long c = n; __asm__ volatile("rep stosb" : "+D"(d), "+c"(c) : "a"(i) : "memory"); }
        double stos = now() - t;
        t = now();
        for (long i = 0; i < times; i++) { void *d = a; const void *s = b; long c = n; __asm__ volatile("rep movsb" : "+D"(d), "+S"(s), "+c"(c) :: "memory"); }
        double movs = now() - t;
        printf("%6ld bytes: rep stosb %7.1f ns, rep movsb %7.1f ns\n", n, stos / times * 1e9, movs / times * 1e9);
    }
    return 0;
}

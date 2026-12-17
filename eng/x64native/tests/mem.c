// Memory that x86-64 code writes: atomic operations and stores, on the stack, the heap and a new mapping
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>
#include <sys/mman.h>
static double now(void) { struct timespec t; clock_gettime(CLOCK_MONOTONIC, &t); return t.tv_sec + t.tv_nsec * 1e-9; }
static void atomics(const char *what, volatile int *p)
{
    double t = now();
    for (int i = 0; i < 10000000; i++) __atomic_fetch_or(p, i & 1, __ATOMIC_SEQ_CST);
    double a = now() - t;
    t = now();
    for (int i = 0; i < 10000000; i++) *p += i;
    double s = now() - t;
    printf("%-8s lock or: %5.1f ns, add to memory: %5.1f ns\n", what, a * 100, s * 100);
}
int main(void)
{
    volatile int local = 0;
    atomics("stack", &local);
    atomics("heap", malloc(64));
    volatile int *m = mmap(NULL, 4096, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    atomics("mmap", m);
    char *b = malloc(1 << 20);
    double t = now();
    for (int i = 0; i < 2000; i++) memset(b, i, 1 << 20);
    printf("memset of 1 MiB: %.1f us\n", (now() - t) / 2000 * 1e6);
    return 0;
}

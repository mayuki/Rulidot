// What a read of each clock costs a program, by the C library (which has it from the kernel's vDSO where there is
// one) and by the system call: docs/guest-cpu-engine.md, The guest's clocks without a system call.
//   clockbench [N]      N calls of each (default 2,000,000); a line "NAME  T ns" each
#define _GNU_SOURCE
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <sys/auxv.h>
#include <sys/syscall.h>
#include <sys/time.h>
#include <time.h>
#include <unistd.h>

static uint64_t ns(const struct timespec *t) { return (uint64_t)t->tv_sec * 1000000000ull + (uint64_t)t->tv_nsec; }

// (the system call, so that the measure is the same with a vDSO and without)
static uint64_t now(void)
{
    struct timespec t;
    syscall(SYS_clock_gettime, CLOCK_MONOTONIC, &t);
    return ns(&t);
}

#define TIME(label, n, statement) do { \
    uint64_t t0 = now(); \
    for (long i = 0; i < (n); i++) { statement; } \
    uint64_t t1 = now(); \
    printf("%-46s %7.1f ns\n", label, (double)(t1 - t0) / (double)(n)); \
} while (0)

int main(int argc, char **argv)
{
    long n = argc > 1 ? atol(argv[1]) : 2000000;
    struct timespec t;
    struct timeval tv;
    volatile uint64_t sink = 0;

    printf("AT_SYSINFO_EHDR %#lx\n", getauxval(AT_SYSINFO_EHDR));
    TIME("getppid (system call)", n, sink += (uint64_t)syscall(SYS_getppid));
    TIME("clock_gettime(MONOTONIC), system call", n, syscall(SYS_clock_gettime, CLOCK_MONOTONIC, &t); sink += (uint64_t)t.tv_nsec);
    TIME("clock_gettime(MONOTONIC), libc", n, clock_gettime(CLOCK_MONOTONIC, &t); sink += (uint64_t)t.tv_nsec);
    TIME("clock_gettime(REALTIME), libc", n, clock_gettime(CLOCK_REALTIME, &t); sink += (uint64_t)t.tv_nsec);
    TIME("clock_gettime(MONOTONIC_COARSE), libc", n, clock_gettime(CLOCK_MONOTONIC_COARSE, &t); sink += (uint64_t)t.tv_nsec);
    TIME("clock_gettime(BOOTTIME), libc", n, clock_gettime(CLOCK_BOOTTIME, &t); sink += (uint64_t)t.tv_nsec);
    TIME("clock_gettime(PROCESS_CPUTIME_ID), libc", n / 4, clock_gettime(CLOCK_PROCESS_CPUTIME_ID, &t); sink += (uint64_t)t.tv_nsec);
    TIME("gettimeofday, libc", n, gettimeofday(&tv, NULL); sink += (uint64_t)tv.tv_usec);
    TIME("clock_getres(MONOTONIC), libc", n, clock_getres(CLOCK_MONOTONIC, &t); sink += (uint64_t)t.tv_nsec);
    TIME("time(), libc", n, sink += (uint64_t)time(NULL));
    return 0;
}

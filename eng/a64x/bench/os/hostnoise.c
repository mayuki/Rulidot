// hostnoise: what the host does to a loop by itself, with no Rulidot at all (docs/process-start-performance.md, Free
// page reporting is not what moves a system call's time). Built for the x64 host (build.sh).
//   hostnoise CPU SECONDS      prints "seconds mul adds l2 code": ns for an iteration of each loop, run one after another
// Pinned to one CPU, without a pause:
//   mul   a chain of multiplications: the CPU's clock and nothing else
//   adds  twenty additions that do not wait for each other: all that the core gives in a cycle, and no memory. Twice the
//         time is half of the core: its other hardware thread has the other half
//   l2    loads from 1 MiB that wait for each other, with a branch that depends on the data: the core's caches
//   code  calls of 4,096 small functions on pages of their own (16 MiB), in an order mixed once: the instruction
//         caches and the TLB for code, as a kernel's code is to them
// On a virtual machine whose host has other tenants, adds takes twice as long, and l2 and code up to two to three times,
// for milliseconds to seconds while mul stays where it is: what a loop of system calls shows as rounds twice as long.
#define _GNU_SOURCE
#include <sched.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <time.h>

static uint64_t now_ns(void)
{
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return (uint64_t)ts.tv_sec * 1000000000ull + (uint64_t)ts.tv_nsec;
}

static void adds(long n)
{
    __asm__ volatile("1:\n.rept 2\nadd $1, %%rax\nadd $1, %%rbx\nadd $1, %%rcx\nadd $1, %%rdx\nadd $1, %%rsi\nadd $1, %%rdi\n"
                     "add $1, %%r8\nadd $1, %%r9\nadd $1, %%r10\nadd $1, %%r11\n.endr\ndec %0\njnz 1b\n"
                     : "+r"(n) : : "rax", "rbx", "rcx", "rdx", "rsi", "rdi", "r8", "r9", "r10", "r11", "cc");
}

static volatile uint64_t sink;
typedef uint64_t (*function)(uint64_t);

int main(int argc, char **argv)
{
    int cpu = argc > 1 ? atoi(argv[1]) : 0, seconds = argc > 2 ? atoi(argv[2]) : 30;
    cpu_set_t set;
    CPU_ZERO(&set);
    CPU_SET(cpu, &set);
    sched_setaffinity(0, sizeof set, &set);

    const int entries = 1 << 18, functions = 4096, loops = 200000;
    uint32_t *table = malloc(entries * sizeof *table), x = 12345;
    for (int i = 0; i < entries; i++) {
        x = x * 1664525u + 1013904223u;
        table[i] = x;
    }
    // Each function is "lea rax, [rdi + rdi * 2 + 1]; ret" somewhere on its page
    static const uint8_t body[] = { 0x48, 0x8d, 0x44, 0x7f, 0x01, 0xc3 };
    uint8_t *code = mmap(0, (size_t)functions * 4096, PROT_READ | PROT_WRITE | PROT_EXEC, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    function *order = malloc(functions * sizeof *order);
    if (code == MAP_FAILED) return 1;
    for (int i = 0; i < functions; i++) {
        uint8_t *at = code + (size_t)i * 4096 + (i * 64) % 4032;
        memcpy(at, body, sizeof body);
        order[i] = (function)at;
    }
    for (int i = functions - 1; i > 0; i--) {
        x = x * 1664525u + 1013904223u;
        int j = (x >> 8) % (i + 1);
        function swap = order[i];
        order[i] = order[j];
        order[j] = swap;
    }

    uint64_t start = now_ns();
    while (now_ns() - start < (uint64_t)seconds * 1000000000ull) {
        uint64_t a = 3, t0 = now_ns();
        for (int i = 0; i < loops; i++) a = a * 0x9e3779b97f4a7c15ull + i;
        uint64_t tm = now_ns();
        adds(loops);
        uint64_t t1 = now_ns(), b = a, c = 1;
        for (int i = 0; i < loops; i++) {
            b = table[(b ^ i) & (entries - 1)] + (b >> 7);
            if (b & 64) c += b; else c ^= b;
        }
        uint64_t t2 = now_ns(), d = c;
        for (int round = 0; round < 20; round++)
            for (int i = 0; i < functions; i++) d = order[i](d);
        uint64_t t3 = now_ns();
        sink = a + b + c + d;
        printf("%.2f %.3f %.3f %.3f %.3f\n", (t0 - start) / 1e9, (double)(tm - t0) / loops, (double)(t1 - tm) / loops, (double)(t2 - t1) / loops, (t3 - t2) / (20.0 * functions));
    }
    return 0;
}

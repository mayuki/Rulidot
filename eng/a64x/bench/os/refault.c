// refault: what it costs the host to give memory back and to touch it again, as free page reporting has it do
// (docs/architecture.md, Free page reporting). Built for the host (build.sh); Linux.
//   refault MIB OFFSET_KIB HUGE BLOCK_MIB
// Maps MIB of memory that starts OFFSET_KIB past a multiple of 2 MiB, asks for huge pages for it (HUGE 1) or for
// none (0), and three times writes every 4 KiB page of it and gives blocks of BLOCK_MIB back (madvise with
// MADV_DONTNEED): every second block the first two times, as when a guest frees part of what it has, and all of
// them the last time. For each step: its time, the faults it took, the huge pages the system allocated and split
// (the system's counters, so nothing else should be at work), and how much of the memory is on huge pages.
//   refault 192 0 1 4       a guarded memory as it is: a reported block is two huge pages
//   refault 192 1984 1 4    as it was before it started at a multiple of 2 MiB: every block ends inside two
//   refault 192 0 0 4       RULIDOT_HUGEPAGES=0
#define _GNU_SOURCE
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/resource.h>
#include <time.h>

static double now_ms(void)
{
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return ts.tv_sec * 1e3 + ts.tv_nsec / 1e6;
}

static long faults(void)
{
    struct rusage usage;
    getrusage(RUSAGE_SELF, &usage);
    return usage.ru_minflt;
}

// A counter of /proc/vmstat (0 where the kernel has none of the name)
static long counter(const char *name)
{
    FILE *f = fopen("/proc/vmstat", "r");
    char key[64];
    long value, found = 0;
    if (!f) return 0;
    while (fscanf(f, "%63s %ld", key, &value) == 2) if (!strcmp(key, name)) found = value;
    fclose(f);
    return found;
}

static long on_huge_pages_mib(void)
{
    FILE *f = fopen("/proc/self/smaps_rollup", "r");
    char line[256];
    long kb = 0;
    if (!f) return 0;
    while (fgets(line, sizeof line, f)) sscanf(line, "AnonHugePages: %ld", &kb);
    fclose(f);
    return kb >> 10;
}

int main(int argc, char **argv)
{
    if (argc < 5) {
        fprintf(stderr, "usage: refault MIB OFFSET_KIB HUGE BLOCK_MIB\n");
        return 2;
    }
    const size_t large = 2 << 20;
    size_t size = (size_t)atol(argv[1]) << 20, offset = (size_t)atol(argv[2]) << 10, block = (size_t)atol(argv[4]) << 20;
    int huge = atoi(argv[3]);
    char *mapped = mmap(0, size + 2 * large, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_NORESERVE, -1, 0);
    if (mapped == MAP_FAILED) return 1;
    char *p = (char *)(((uintptr_t)mapped + large - 1) & ~(uintptr_t)(large - 1)) + offset;
    madvise(mapped, size + 2 * large, huge ? MADV_HUGEPAGE : MADV_NOHUGEPAGE);
    printf("%zu MiB from %zu KiB past a multiple of 2 MiB, huge pages %s, given back in blocks of %zu MiB\n", size >> 20, offset >> 10, huge ? "asked for" : "not asked for", block >> 20);
    for (int round = 0; round < 3; round++) {
        long faults0 = faults(), allocated0 = counter("thp_fault_alloc"), split0 = counter("thp_split_pmd");
        double t0 = now_ms();
        for (size_t i = 0; i < size; i += 4096) p[i] = 1;
        double t1 = now_ms();
        long faults1 = faults(), allocated1 = counter("thp_fault_alloc"), huge1 = on_huge_pages_mib();
        size_t blocks = 0;
        for (size_t i = 0; i + block <= size; i += block)
            if (round == 2 || (i / block) % 2 == 0) {
                madvise(p + i, block, MADV_DONTNEED);
                blocks++;
            }
        double t2 = now_ms();
        printf("  written in %6.1f ms (%5.0f ns a 4 KiB page; %6ld faults, %4ld huge pages allocated, %4ld MiB on huge pages); "
               "%4zu MiB given back in %6.2f ms (%5.1f us a block; %3ld huge pages split, %4ld MiB left on huge pages)\n",
               t1 - t0, (t1 - t0) * 1e6 / (size / 4096), faults1 - faults0, allocated1 - allocated0, huge1,
               blocks * block >> 20, t2 - t1, blocks ? (t2 - t1) * 1e3 / blocks : 0, counter("thp_split_pmd") - split0, on_huge_pages_mib());
    }
    return 0;
}

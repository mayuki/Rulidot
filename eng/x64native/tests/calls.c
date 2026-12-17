// System calls of x86-64 code: how long one takes, each way it can go (the same program for the host)
#define _GNU_SOURCE
#include <stdio.h>
#include <stdlib.h>
#include <time.h>
#include <unistd.h>
#include <fcntl.h>
#include <sys/syscall.h>
static double now(void) { struct timespec t; clock_gettime(CLOCK_MONOTONIC, &t); return t.tv_sec + t.tv_nsec * 1e-9; }
int main(int argc, char **argv)
{
    long n = argc > 1 ? atol(argv[1]) : 200000;
    double t = now();
    for (long i = 0; i < n; i++) syscall(SYS_getppid);
    double ppid = now() - t;
    t = now();
    for (long i = 0; i < n; i++) syscall(SYS_arch_prctl, 0x1011, 0);
    double here = now() - t;
    int z = open("/dev/zero", O_RDONLY), nul = open("/dev/null", O_WRONLY);
    char b[1];
    t = now();
    for (long i = 0; i < n; i++) { read(z, b, 1); write(nul, b, 1); }
    double rw = now() - t;
    printf("getppid %.0f ns, arch_prctl (answered by the CPU) %.0f ns, read+write of a byte %.0f ns\n", ppid / n * 1e9, here / n * 1e9, rw / n * 1e9);
    return 0;
}

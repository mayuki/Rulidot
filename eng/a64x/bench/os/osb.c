// osb: micro-benchmarks of what the operating system does for a program (system calls, faults, processes).
// Built static for the aarch64 guest and for the x64 host (build.sh): the same source on every system that is
// compared (docs/process-start-performance.md).
//   osb MODE [N [ARG]]      prints "MODE N total_ms ns_per_op"
#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <pthread.h>
#include <sched.h>
#include <signal.h>
#include <spawn.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/stat.h>
#include <sys/syscall.h>
#include <sys/wait.h>
#include <time.h>
#include <unistd.h>

extern char **environ;

static uint64_t now_ns(void)
{
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return (uint64_t)ts.tv_sec * 1000000000ull + (uint64_t)ts.tv_nsec;
}

static void die(const char *what)
{
    perror(what);
    exit(2);
}

static volatile uint64_t sink;

static void *thread_main(void *arg)
{
    return arg;
}

static void on_signal(int number)
{
    (void)number;
}

int main(int argc, char **argv)
{
    if (argc < 2) {
        fprintf(stderr, "usage: osb MODE [N [ARG]]\n");
        return 2;
    }
    const char *mode = argv[1];
    long n = argc > 2 ? atol(argv[2]) : 1000;
    const char *arg = argc > 3 ? argv[3] : NULL;
    if (!strcmp(mode, "exit")) return 0; // (what forkexec runs)

    uint64_t t0 = now_ns();
    if (!strcmp(mode, "empty")) {
        // The loop alone, and the clock
        for (long i = 0; i < n; i++) sink += i;
    } else if (!strcmp(mode, "getppid")) {
        for (long i = 0; i < n; i++) sink += syscall(SYS_getppid);
    } else if (!strcmp(mode, "clock")) {
        // (the vDSO where there is one, a system call where not)
        struct timespec ts;
        for (long i = 0; i < n; i++) { clock_gettime(CLOCK_MONOTONIC, &ts); sink += ts.tv_nsec; }
    } else if (!strcmp(mode, "read")) {
        int fd = open("/dev/zero", O_RDONLY);
        if (fd < 0) die("open /dev/zero");
        char c;
        for (long i = 0; i < n; i++) if (read(fd, &c, 1) != 1) die("read");
    } else if (!strcmp(mode, "write")) {
        int fd = open("/dev/null", O_WRONLY);
        if (fd < 0) die("open /dev/null");
        char c = 0;
        for (long i = 0; i < n; i++) if (write(fd, &c, 1) != 1) die("write");
    } else if (!strcmp(mode, "stat")) {
        struct stat st;
        for (long i = 0; i < n; i++) if (stat(arg ? arg : "/", &st)) die("stat");
    } else if (!strcmp(mode, "open")) {
        for (long i = 0; i < n; i++) {
            int fd = open(arg ? arg : "/dev/null", O_RDONLY);
            if (fd < 0) die("open");
            close(fd);
        }
    } else if (!strcmp(mode, "mmap")) {
        // A mapping made and given up, never touched
        for (long i = 0; i < n; i++) {
            void *p = mmap(NULL, 65536, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
            if (p == MAP_FAILED) die("mmap");
            munmap(p, 65536);
        }
    } else if (!strcmp(mode, "fault")) {
        // First writes to the pages of an anonymous mapping: a fault each
        size_t size = (size_t)n * 4096;
        char *p = mmap(NULL, size, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
        if (p == MAP_FAILED) die("mmap");
        t0 = now_ns();
        for (long i = 0; i < n; i++) p[(size_t)i * 4096] = 1;
    } else if (!strcmp(mode, "touch")) {
        // The same pages a second time: no fault, the cost of the loop and of the TLB
        size_t size = (size_t)n * 4096;
        char *p = mmap(NULL, size, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
        if (p == MAP_FAILED) die("mmap");
        for (long i = 0; i < n; i++) p[(size_t)i * 4096] = 1;
        t0 = now_ns();
        for (long i = 0; i < n; i++) p[(size_t)i * 4096] = 2;
    } else if (!strcmp(mode, "mprotect")) {
        char *p = mmap(NULL, 65536, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
        if (p == MAP_FAILED) die("mmap");
        p[0] = 1;
        t0 = now_ns();
        for (long i = 0; i < n; i++) {
            mprotect(p, 4096, PROT_READ);
            mprotect(p, 4096, PROT_READ | PROT_WRITE);
        }
    } else if (!strcmp(mode, "pipe")) {
        // Two processes that pass a byte back and forth: two switches a round
        int a[2], b[2];
        if (pipe(a) || pipe(b)) die("pipe");
        pid_t pid = fork();
        if (pid < 0) die("fork");
        char c = 0;
        if (pid == 0) {
            close(a[1]);
            close(b[0]);
            for (;;) {
                if (read(a[0], &c, 1) != 1) _exit(0);
                if (write(b[1], &c, 1) != 1) _exit(0);
            }
        }
        t0 = now_ns();
        for (long i = 0; i < n; i++) {
            if (write(a[1], &c, 1) != 1) die("write");
            if (read(b[0], &c, 1) != 1) die("read");
        }
        uint64_t t1 = now_ns();
        close(a[1]);
        waitpid(pid, NULL, 0);
        printf("%-10s %8ld %9.2f ms %10.0f ns/op\n", mode, n, (t1 - t0) / 1e6, (double)(t1 - t0) / n);
        return 0;
    } else if (!strcmp(mode, "selfpipe")) {
        // A pipe written and read by one process: two system calls, no switch
        int a[2];
        if (pipe(a)) die("pipe");
        char c = 0;
        for (long i = 0; i < n; i++) {
            if (write(a[1], &c, 1) != 1) die("write");
            if (read(a[0], &c, 1) != 1) die("read");
        }
    } else if (!strcmp(mode, "yield")) {
        for (long i = 0; i < n; i++) sched_yield();
    } else if (!strcmp(mode, "fork")) {
        // fork, the child's exit, the parent's wait
        for (long i = 0; i < n; i++) {
            pid_t pid = fork();
            if (pid < 0) die("fork");
            if (pid == 0) _exit(0);
            if (waitpid(pid, NULL, 0) != pid) die("waitpid");
        }
    } else if (!strcmp(mode, "vfork")) {
        for (long i = 0; i < n; i++) {
            pid_t pid = vfork();
            if (pid < 0) die("vfork");
            if (pid == 0) _exit(0);
            if (waitpid(pid, NULL, 0) != pid) die("waitpid");
        }
    } else if (!strcmp(mode, "forkexec") || !strcmp(mode, "vforkexec") || !strcmp(mode, "spawn")) {
        // A program started and waited for: this one with "exit", or the program named
        char *self_args[] = { argv[0], "exit", NULL };
        char *other_args[] = { (char *)arg, NULL };
        char **args = arg ? other_args : self_args;
        const char *path = arg ? arg : argv[0];
        for (long i = 0; i < n; i++) {
            pid_t pid;
            if (mode[0] == 's') {
                if (posix_spawn(&pid, path, NULL, NULL, args, environ)) die("posix_spawn");
            } else {
                pid = mode[0] == 'v' ? vfork() : fork();
                if (pid < 0) die("fork");
                if (pid == 0) {
                    execve(path, args, environ);
                    _exit(127);
                }
            }
            int status;
            if (waitpid(pid, &status, 0) != pid) die("waitpid");
            if (!WIFEXITED(status) || WEXITSTATUS(status)) { fprintf(stderr, "child: status %x\n", status); return 2; }
        }
    } else if (!strcmp(mode, "thread")) {
        for (long i = 0; i < n; i++) {
            pthread_t t;
            if (pthread_create(&t, NULL, thread_main, NULL)) die("pthread_create");
            pthread_join(t, NULL);
        }
    } else if (!strcmp(mode, "signal")) {
        // A signal to oneself, with a handler: a delivery and a sigreturn
        signal(SIGUSR1, on_signal);
        for (long i = 0; i < n; i++) raise(SIGUSR1);
    } else {
        fprintf(stderr, "osb: unknown mode %s\n", mode);
        return 2;
    }
    uint64_t t1 = now_ns();
    printf("%-10s %8ld %9.2f ms %10.0f ns/op\n", mode, n, (t1 - t0) / 1e6, (double)(t1 - t0) / n);
    return 0;
}

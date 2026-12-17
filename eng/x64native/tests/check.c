// x86-64 code under the guest's kernel: a static program of glibc's that checks what x86-64's ABI is made of.
#define _GNU_SOURCE
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>
#include <fcntl.h>
#include <errno.h>
#include <signal.h>
#include <setjmp.h>
#include <time.h>
#include <pthread.h>
#include <sys/stat.h>
#include <sys/mman.h>
#include <sys/utsname.h>
#include <sys/wait.h>
#include <sys/epoll.h>
#include <sys/syscall.h>
#include <sys/time.h>
#include <sys/resource.h>

static int failures;
#define CHECK(cond, ...) do { if (!(cond)) { failures++; printf("FAIL %s:%d: ", __FILE__, __LINE__); printf(__VA_ARGS__); printf("\n"); } } while (0)

static volatile sig_atomic_t got;
static void on_usr1(int sig, siginfo_t *info, void *uc) { got = sig; (void)info; (void)uc; }
static sigjmp_buf jump;
static void on_segv(int sig) { siglongjmp(jump, sig); }
static void on_alarm(int sig) { got = sig; }
static __thread int tls_value = 42;
static void *thread_main(void *arg) { tls_value = (int)(long)arg; return (void *)(long)(tls_value * 2); }

int main(int argc, char **argv)
{
    struct utsname u;
    CHECK(uname(&u) == 0 && strcmp(u.machine, "x86_64") == 0, "uname machine %s", u.machine);
    printf("uname: %s %s %s\n", u.sysname, u.release, u.machine);

    // files: open flags, stat layout
    int fd = open("/tmp/x64-check", O_CREAT | O_TRUNC | O_WRONLY, 0640);
    CHECK(fd >= 0, "open: %d", errno);
    CHECK(write(fd, "0123456789", 10) == 10, "write");
    struct stat st;
    CHECK(fstat(fd, &st) == 0 && st.st_size == 10 && S_ISREG(st.st_mode) && (st.st_mode & 0777) == 0640, "fstat size %ld mode %o", (long)st.st_size, st.st_mode);
    close(fd);
    CHECK(stat("/tmp/x64-check", &st) == 0 && st.st_size == 10 && st.st_nlink == 1, "stat size %ld nlink %ld", (long)st.st_size, (long)st.st_nlink);
    CHECK(open("/tmp/x64-check", O_RDONLY | O_DIRECTORY) < 0 && errno == ENOTDIR, "O_DIRECTORY on a file: errno %d", errno);
    fd = open("/tmp", O_RDONLY | O_DIRECTORY);
    CHECK(fd >= 0, "O_DIRECTORY on a directory: errno %d", errno);
    int fl = fcntl(fd, F_GETFL);
    CHECK((fl & O_DIRECTORY) != 0, "F_GETFL %x has O_DIRECTORY %x", fl, O_DIRECTORY);
    close(fd);
    CHECK(unlink("/tmp/x64-check") == 0, "unlink");

    // memory: malloc (brk or mmap), a large mmap
    char *big = malloc(64 << 20);
    CHECK(big != NULL, "malloc");
    memset(big, 7, 64 << 20);
    free(big);
    void *m = mmap(NULL, 1 << 20, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    CHECK(m != MAP_FAILED && (unsigned long)m < (1UL << 47), "mmap %p", m);

    // epoll: the packed struct
    int ep = epoll_create1(0), p[2];
    CHECK(pipe(p) == 0, "pipe");
    struct epoll_event ev = { .events = EPOLLIN, .data.u64 = 0x1122334455667788ULL }, out[4];
    CHECK(epoll_ctl(ep, EPOLL_CTL_ADD, p[0], &ev) == 0, "epoll_ctl %d", errno);
    write(p[1], "x", 1);
    int n = epoll_wait(ep, out, 4, 1000);
    CHECK(n == 1 && out[0].data.u64 == 0x1122334455667788ULL && out[0].events == EPOLLIN, "epoll_wait %d %llx %x", n, (unsigned long long)out[0].data.u64, out[0].events);

    // processes
    pid_t child = fork();
    if (child == 0) _exit(7);
    int status;
    CHECK(waitpid(child, &status, 0) == child && WIFEXITED(status) && WEXITSTATUS(status) == 7, "fork/wait %x", status);

    // threads, TLS
    pthread_t t;
    void *ret;
    CHECK(pthread_create(&t, NULL, thread_main, (void *)21) == 0, "pthread_create");
    CHECK(pthread_join(t, &ret) == 0 && (long)ret == 42 && tls_value == 42, "thread %ld tls %d", (long)ret, tls_value);

    // signals: a handler with siginfo, a fault caught and jumped out of, alarm
    struct sigaction sa = { .sa_sigaction = on_usr1, .sa_flags = SA_SIGINFO };
    sigaction(SIGUSR1, &sa, NULL);
    kill(getpid(), SIGUSR1);
    CHECK(got == SIGUSR1, "SIGUSR1 handler: %d", got);
    signal(SIGSEGV, on_segv);
    int sig = sigsetjmp(jump, 1);
    if (sig == 0) *(volatile int *)16 = 1;
    CHECK(sig == SIGSEGV, "SIGSEGV caught: %d", sig);
    got = 0;
    signal(SIGALRM, on_alarm);
    alarm(1);
    pause();
    CHECK(got == SIGALRM, "alarm: %d", got);

    // floating point across a system call and a signal
    volatile double x = 1.5;
    for (int i = 0; i < 10; i++) { x = x * 1.25; getppid(); }
    CHECK(x > 13.96 && x < 13.98, "double %f", x);

    struct timespec ts;
    CHECK(clock_gettime(CLOCK_REALTIME, &ts) == 0 && ts.tv_sec > 1700000000, "clock %ld", (long)ts.tv_sec);
    CHECK(time(NULL) > 1700000000, "time");

    printf("%s: %d failures\n", argv[0], failures);
    return failures != 0;
}

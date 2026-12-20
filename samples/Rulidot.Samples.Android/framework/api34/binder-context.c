// API 34 Binder regression test. The framework uses /dev/binder, leaving
// /dev/hwbinder free in --binder. Ask that driver for the actual caller SID.
#define _GNU_SOURCE
#include <fcntl.h>
#include <linux/android/binder.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <sys/mman.h>
#include <sys/wait.h>
#include <unistd.h>

static const char shell[] = "u:r:shell:s0";

static int send_call(int fd)
{
    // A one-way transaction stays queued after this process exits.
    struct __attribute__((packed)) {
        uint32_t cmd;
        struct binder_transaction_data data;
    } tx = { .cmd = BC_TRANSACTION, .data = { .code = 1, .flags = TF_ONE_WAY } };
    struct binder_write_read io = {
        .write_size = sizeof(tx), .write_buffer = (uintptr_t)&tx
    };
    if (ioctl(fd, BINDER_WRITE_READ, &io) || io.write_consumed != sizeof(tx)) {
        perror("send Binder transaction");
        return 1;
    }
    return 0;
}

int main(int argc, char **argv)
{
    int fd = open("/dev/hwbinder", O_RDWR | O_CLOEXEC);
    if (fd < 0) { perror("/dev/hwbinder"); return 1; }
    if (argc == 2 && !strcmp(argv[1], "send")) return send_call(fd);

    const size_t size = 64 * 1024;
    void *base = mmap(NULL, size, PROT_READ, MAP_PRIVATE, fd, 0);
    struct flat_binder_object manager = { .flags = FLAT_BINDER_FLAG_TXN_SECURITY_CTX };
    if (base == MAP_FAILED || ioctl(fd, BINDER_SET_CONTEXT_MGR_EXT, &manager)) {
        perror("register hwbinder context manager");
        return 1;
    }
    // Change domain before opening the client's file. The security context
    // belongs to the credentials at open time, not to an arbitrary PID.
    pid_t pid = fork();
    if (!pid) {
        execl("/system/bin/runcon", "runcon", shell, argv[0], "send", (char *)NULL);
        perror("runcon");
        _exit(1);
    }
    int status;
    if (pid < 0 || waitpid(pid, &status, 0) != pid ||
        !WIFEXITED(status) || WEXITSTATUS(status)) return 1;

    uint32_t enter = BC_ENTER_LOOPER;
    struct __attribute__((packed)) {
        uint32_t noop, cmd;
        struct binder_transaction_data_secctx data;
    } rx = {0};
    struct binder_write_read io = {
        .write_size = sizeof(enter), .write_buffer = (uintptr_t)&enter,
        .read_size = sizeof(rx), .read_buffer = (uintptr_t)&rx
    };
    if (ioctl(fd, BINDER_WRITE_READ, &io)) { perror("read transaction"); return 1; }
    uintptr_t ctx = rx.data.secctx;
    if (io.read_consumed != sizeof(rx) || rx.noop != BR_NOOP ||
        rx.cmd != BR_TRANSACTION_SEC_CTX || rx.data.transaction_data.code != 1 ||
        ctx - (uintptr_t)base > size - sizeof(shell) ||
        memcmp((void *)ctx, shell, sizeof(shell))) {
        fprintf(stderr, "Invalid Binder context (command %#x)\n", rx.cmd);
        return 1;
    }
    printf("Binder BR_TRANSACTION_SEC_CTX OK: %s\n", (char *)ctx);
    return 0;
}

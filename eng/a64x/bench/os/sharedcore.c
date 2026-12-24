// sharedcore: is a slow round of a system call the host's, whose other work shares the core? (docs/
// process-start-performance.md, Free page reporting is not what moves a system call's time). Built static for the
// aarch64 guest (build.sh).
//   sharedcore ITERATIONS ROUNDS [ADDS]
// Each round is ITERATIONS of stat between two runs of two small loops, all on the guest's one thread:
//   adds   sixteen additions that do not wait for each other: as many as the core gives in a cycle, and no memory.
//          Where another hardware thread of the core is busy it gets half of the core and takes twice as long
//   chain  multiplications that wait for each other: the clock alone, which a busy neighbour does not change
// Prints how stat's rounds are where adds ran at its full speed (within an eighth of ADDS, ns: the least of the run
// if it is not given, which is wrong for a run that shared its core from its first round to its last), where it was
// slowed in part, and where it took more than 1.6 times as long; and the rank correlation of the two. Compare builds
// by the rounds of the first. Nothing sleeps, prints or changes process between the rounds on purpose: after a pause
// the core is shared or not anew, and what was measured before the pause says nothing of what comes after it.
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <sys/stat.h>
#include <time.h>

static double now_ns(void)
{
    struct timespec ts;
    clock_gettime(CLOCK_MONOTONIC, &ts);
    return ts.tv_sec * 1e9 + ts.tv_nsec;
}

static double adds(long n)
{
    double start = now_ns();
    long left = n;
    __asm__ volatile("1:\n.rept 2\nadd x2, x2, #1\nadd x3, x3, #1\nadd x4, x4, #1\nadd x5, x5, #1\n"
                     "add x6, x6, #1\nadd x7, x7, #1\nadd x9, x9, #1\nadd x10, x10, #1\n.endr\n"
                     "subs %0, %0, #1\nb.ne 1b\n"
                     : "+r"(left) : : "x2", "x3", "x4", "x5", "x6", "x7", "x9", "x10", "cc");
    return (now_ns() - start) / n;
}

static double chain(long n)
{
    double start = now_ns();
    long left = n, a = 3;
    __asm__ volatile("1:\nmul %1, %1, %1\nmul %1, %1, %1\nsubs %0, %0, #1\nb.ne 1b\n" : "+r"(left), "+r"(a) : : "cc");
    return (now_ns() - start) / n / 2;
}

struct round { double call, adds, chain; };
static int by_call(const void *a, const void *b) { double x = ((const struct round *)a)->call, y = ((const struct round *)b)->call; return (x > y) - (x < y); }
static int by_adds(const void *a, const void *b) { double x = ((const struct round *)a)->adds, y = ((const struct round *)b)->adds; return (x > y) - (x < y); }

int main(int argc, char **argv)
{
    if (argc < 3) {
        fprintf(stderr, "usage: sharedcore ITERATIONS ROUNDS [ADDS]\n");
        return 2;
    }
    long n = atol(argv[1]);
    int rounds = atoi(argv[2]);
    struct stat st;
    struct round *all = malloc(rounds * sizeof *all);
    if (n < 1 || rounds < 1 || !all) return 1;
    // The kernel's code and the loops are compiled before anything is measured
    adds(3000000);
    chain(3000000);
    for (int i = 0; i < 400000; i++) if (stat("/etc/passwd", &st)) return 1;
    double a0 = adds(60000), c0 = chain(30000);
    for (int r = 0; r < rounds; r++) {
        double start = now_ns();
        for (long i = 0; i < n; i++) if (stat("/etc/passwd", &st)) return 1;
        double call = (now_ns() - start) / n, a1 = adds(60000), c1 = chain(30000);
        all[r] = (struct round){ call, (a0 + a1) / 2, (c0 + c1) / 2 };
        a0 = a1;
        c0 = c1;
    }

    // Spearman's rank correlation: a round's place by its call against its place by adds
    double apart = 0;
    qsort(all, rounds, sizeof *all, by_call);
    double least = all[0].call, *place = malloc(rounds * sizeof *place);
    struct round *order = malloc(rounds * sizeof *order);
    if (!place || !order) return 1;
    for (int r = 0; r < rounds; r++) order[r] = (struct round){ r, all[r].adds, 0 };
    qsort(order, rounds, sizeof *order, by_adds);
    for (int r = 0; r < rounds; r++) apart += (order[r].call - r) * (order[r].call - r);
    double alone = argc > 3 ? atof(argv[3]) : order[0].adds;
    printf("stat: %d rounds of %ld, least %.0f, median %.0f ns; adds least %.2f ns; rank correlation %.2f\n", rounds, n, least,
           all[rounds / 2].call, order[0].adds, rounds > 1 ? 1 - 6 * apart / ((double)rounds * ((double)rounds * rounds - 1)) : 0);
    const char *names[] = { "adds at full speed", "adds slowed in part", "adds over 1.6 times" };
    for (int class = 0; class < 3; class++) {
        int count = 0, slow = 0;
        double clock = 0;
        for (int r = 0; r < rounds; r++) {
            int of = all[r].adds < 1.125 * alone ? 0 : all[r].adds <= 1.6 * alone ? 1 : 2;
            if (of != class) continue;
            place[count++] = all[r].call; // In stat's order, as all is
            slow += all[r].call > 1.4 * least;
            clock += all[r].chain;
        }
        if (count) printf("  %s: %5d rounds, tenth %4.0f, median %4.0f, ninetieth %4.0f ns; over 1.4 times the least %3.0f%%; chain %.2f ns\n",
                          names[class], count, place[count / 10], place[count / 2], place[count * 9 / 10], 100.0 * slow / count, clock / count);
    }
    return 0;
}

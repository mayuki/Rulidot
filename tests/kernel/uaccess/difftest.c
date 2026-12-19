// SPDX-License-Identifier: GPL-2.0-only
/*
 * Linux's generic strncpy_from_user() and strnlen_user() (lib/) against arch/wasm's (mm/; kernel/patches, 0013 and
 * 0014), on a simulated user address space (run.sh compiles all four for the host with kstub.h): the same results,
 * the same bytes in the destination (and none written where the generic code writes none), and the same pages
 * asked of kw_user_addr() in the same order, so the same faults. Each page of user memory is a mapping of the
 * host's of its own between pages that may not be touched, in another order than the user addresses; some are
 * unmapped, and one region ends at TASK_SIZE. Every byte around the string is something else than NUL, so that
 * what is written after a NUL shows.
 *
 * The cases: strings of 0 to 40 bytes, of a page's length and of two, and with no NUL, at each of the first and last
 * 16 or 24 bytes of a page, with no page unmapped or the string's page, the next or the one after it unmapped, for
 * limits around the string's length and others, and the destination at each alignment; then random ones. A case
 * that differs is said (the first 20), with the number of cases and of calls of kw_user_addr() by each.
 */
#define _GNU_SOURCE
#include <stdbool.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/mman.h>
#include <limits.h>

typedef uint8_t u8;
long generic_strncpy_from_user(char *dst, const char *src, long count);
long wasm_strncpy_from_user(char *dst, const char *src, long count);
long generic_strnlen_user(const char *src, long count);
long wasm_strnlen_user(const char *src, long count);

#define TASK_SIZE (1UL << 48)
#define PG 4096UL
#define NP 6
#define LOW 0x400000UL
#define HIGH (TASK_SIZE - NP * PG)

struct upage { unsigned long va; u8 *host; bool mapped; };
static struct upage pages[2 * NP];
#define MAXTRACE 256
static unsigned long trace[MAXTRACE];
static int ntrace;
static long calls;

static struct upage *find(unsigned long va)
{
	for (int i = 0; i < 2 * NP; i++)
		if (pages[i].va == va) return &pages[i];
	return NULL;
}

void *kw_user_addr(const void *uaddr, size_t len, bool write)
{
	unsigned long addr = (unsigned long)uaddr, pg = addr & ~(PG - 1);
	calls++;
	if (write) abort();
	if (addr >= TASK_SIZE || TASK_SIZE - addr < len) return NULL;
	if (len == 0 || (addr & (PG - 1)) + len > PG) {
		fprintf(stderr, "kw_user_addr(%lx, %zu): not within a page\n", addr, len);
		abort();
	}
	if (!ntrace || trace[ntrace - 1] != pg) {
		if (ntrace == MAXTRACE) abort();
		trace[ntrace++] = pg;
	}
	struct upage *p = find(pg);
	if (!p || !p->mapped) return NULL;
	return p->host + (addr & (PG - 1));
}

unsigned long raw_copy_from_user(void *to, const void *from, unsigned long n)
{
	unsigned long addr = (unsigned long)from;
	while (n) {
		unsigned long len = PG - (addr & (PG - 1));
		if (len > n) len = n;
		void *p = kw_user_addr((const void *)addr, len, false);
		if (!p) break;
		memcpy(to, p, len);
		to = (u8 *)to + len; addr += len; n -= len;
	}
	return n;
}

static uint64_t rng = 0x9e3779b97f4a7c15ull;
static uint64_t next(void) { rng ^= rng << 13; rng ^= rng >> 7; rng ^= rng << 17; return rng; }

/* All of user memory garbage that is never NUL, then the string: @len bytes and a NUL (no NUL for len < 0) */
static void setup(unsigned long src, long len, unsigned long unmapped)
{
	for (int i = 0; i < 2 * NP; i++) {
		pages[i].mapped = pages[i].va != unmapped;
		for (unsigned long j = 0; j < PG; j++) pages[i].host[j] = (u8)(1 + next() % 255);
	}
	if (len < 0) return;
	for (long i = 0; i <= len; i++) {
		struct upage *p = find((src + i) & ~(PG - 1));
		if (!p) break;
		p->host[(src + i) & (PG - 1)] = i == len ? 0 : (u8)('a' + (src + i) % 26);
	}
}

#define BUF (16 + 8 + NP * PG + 64)
static u8 gbuf[BUF], nbuf[BUF];
static unsigned long gtrace[MAXTRACE];
static long cases, failures, gcalls, ncalls;

static void fail(const char *what, unsigned long src, long len, long count, int doff, unsigned long unmapped, long g, long n)
{
	if (failures++ < 20)
		fprintf(stderr, "FAIL %s: src %lx len %ld count %ld dst+%d unmapped %lx: generic %ld, wasm %ld\n",
			what, src, len, count, doff, unmapped, g, n);
}

static void one(unsigned long src, long len, long count, int doff, unsigned long unmapped)
{
	/* What either may write: up to count bytes, and no further than the mapped pages */
	unsigned long span = 16 + 8 + (count > 0 ? (unsigned long)count < NP * PG ? (unsigned long)count : NP * PG : 0) + 16;
	long g, n;
	int gn;

	cases++;
	memset(gbuf, 0xa5, span);
	memset(nbuf, 0xa5, span);
	ntrace = 0; calls = 0;
	g = generic_strncpy_from_user((char *)gbuf + 16 + doff, (const char *)src, count);
	gcalls += calls;
	gn = ntrace; memcpy(gtrace, trace, sizeof(trace[0]) * ntrace);
	ntrace = 0; calls = 0;
	n = wasm_strncpy_from_user((char *)nbuf + 16 + doff, (const char *)src, count);
	ncalls += calls;
	if (g != n) fail("strncpy_from_user result", src, len, count, doff, unmapped, g, n);
	else if (memcmp(gbuf, nbuf, span)) {
		unsigned long at = 0;
		while (gbuf[at] == nbuf[at]) at++;
		fail("strncpy_from_user dst bytes", src, len, count, doff, unmapped, (long)at - 16 - doff, gbuf[at] * 1000L + nbuf[at]);
	} else if (gn != ntrace || memcmp(gtrace, trace, sizeof(trace[0]) * gn))
		fail("strncpy_from_user pages", src, len, count, doff, unmapped, gn, ntrace);

	if (doff) return;
	cases++;
	ntrace = 0; calls = 0;
	g = generic_strnlen_user((const char *)src, count);
	gcalls += calls;
	gn = ntrace; memcpy(gtrace, trace, sizeof(trace[0]) * ntrace);
	ntrace = 0; calls = 0;
	n = wasm_strnlen_user((const char *)src, count);
	ncalls += calls;
	if (g != n) fail("strnlen_user result", src, len, count, 0, unmapped, g, n);
	else if (gn != ntrace || memcmp(gtrace, trace, sizeof(trace[0]) * gn))
		fail("strnlen_user pages", src, len, count, 0, unmapped, gn, ntrace);
}

static void counts(unsigned long src, long len, unsigned long unmapped, bool full)
{
	long fixed[] = { -1, 0, 1, 2, 3, 7, 8, 9, 15, 16, 17, 4095, 4096, 4097, 8192, 131072, LONG_MAX };
	long rel[] = { -9, -8, -7, -2, -1, 0, 1, 2, 7, 8, 9, 15, 16 };
	int doffs = full ? 8 : 3, dlist[] = { 0, 1, 7, 2, 3, 4, 5, 6 };
	for (int d = 0; d < doffs; d++) {
		for (unsigned i = 0; i < sizeof fixed / sizeof fixed[0]; i++)
			one(src, len, fixed[i], dlist[d], unmapped);
		if (len >= 0)
			for (unsigned i = 0; i < sizeof rel / sizeof rel[0]; i++)
				if (len + rel[i] > 0) one(src, len, len + rel[i], dlist[d], unmapped);
		if (full)
			for (long c = 18; c < 48; c++) one(src, len, c, dlist[d], unmapped);
	}
}

int main(void)
{
	for (int i = 0; i < 2 * NP; i++) {
		u8 *m = mmap(NULL, 3 * PG, PROT_NONE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
		if (m == MAP_FAILED || mprotect(m + PG, PG, PROT_READ | PROT_WRITE)) { perror("mmap"); return 2; }
		/* (user pages in another order than their host pages) */
		int at = (i * 5) % (2 * NP);
		pages[at].host = m + PG;
		pages[at].va = (at < NP ? LOW : HIGH) + (at % NP) * PG;
	}

	/* Every start near a page's start and end, short and page-long strings, the next page unmapped or not */
	long lens[100];
	int nl = 0;
	lens[nl++] = -1;
	for (long l = 0; l <= 40; l++) lens[nl++] = l;
	for (long l = 4084; l <= 4104; l++) lens[nl++] = l;
	for (long l = 8184; l <= 8200; l += 2) lens[nl++] = l;
	unsigned long offs[64];
	int no = 0;
	for (unsigned long o = 0; o < 16; o++) offs[no++] = o;
	for (unsigned long o = PG - 24; o < PG; o++) offs[no++] = o;
	for (int region = 0; region < 2; region++) {
		unsigned long base = region ? HIGH + 3 * PG : LOW + PG;
		for (int o = 0; o < no; o++)
			for (int l = 0; l < nl; l++) {
				unsigned long src = base + offs[o];
				bool full = lens[l] >= 0 && lens[l] <= 40;
				unsigned long um[] = { 0, src & ~(PG - 1), (src & ~(PG - 1)) + PG, (src & ~(PG - 1)) + 2 * PG };
				for (unsigned u = 0; u < 4; u++) {
					setup(src, lens[l], um[u]);
					counts(src, lens[l], um[u], full);
				}
			}
	}

	/* And random ones */
	for (int r = 0; r < 300000; r++) {
		int region = next() & 1;
		unsigned long base = region ? HIGH : LOW;
		unsigned long src = base + next() % (NP * PG);
		long len = (next() % 8) == 0 ? -1 : (long)(next() % ((next() & 1) ? 64 : 3 * PG));
		unsigned long unmapped = (next() % 3) ? base + (next() % NP) * PG : 0;
		long count = (next() % 4) == 0 ? (long)(next() % 300) - 2 : (long)(next() % (5 * PG));
		setup(src, len, unmapped);
		one(src, len, count, (int)(next() % 8), unmapped);
		one(src, len, count, 0, unmapped);
	}
	printf("%s: %ld cases, %ld that differ; kw_user_addr() called %ld times by the generic code, %ld by arch/wasm's\n",
	       failures ? "FAILED" : "passed", cases, failures, gcalls, ncalls);
	return failures != 0;
}

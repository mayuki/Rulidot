// SPDX-License-Identifier: MIT
// The kernel's vDSO, checked in the guest (tests/Rulidot.Test, VdsoTests): that it is where the kernel says, that
// it has the functions a C library of AArch64 looks up, that the clocks it reads are the system call's clocks, in
// order with them and among processes on several CPUs, and that it reads them without a system call.
//
// It uses no C library: what is checked is the kernel's part, with nothing in between, and the program is then
// built by a compiler alone, for any guest (eng/build-guest-vdsotest.sh; static, AArch64).
//
//   vdsotest [MILLISECONDS [PROCESSES]]    how long each part runs (default 300), and how many processes read the
//                                          clock at the same time (default 4)
// A line "ok: ..." or "FAIL: ..." for each thing checked, then "vdsotest: passed" or "vdsotest: FAILED"; the exit
// status is 0 or 1.

typedef unsigned long u64;
typedef long s64;
typedef unsigned int u32;
typedef unsigned short u16;
typedef unsigned char u8;

struct timespec { s64 tv_sec, tv_nsec; };
struct timeval { s64 tv_sec, tv_usec; };

// ---- system calls (arm64's numbers) ----

#define SYS_write 64
#define SYS_exit_group 94
#define SYS_clock_gettime 113
#define SYS_clock_getres 114
#define SYS_prctl 167
#define SYS_gettimeofday 169
#define SYS_munmap 215
#define SYS_clone 220
#define SYS_mmap 222
#define SYS_wait4 260
#define SYS_openat 56
#define SYS_read 63
#define SYS_close 57

static s64 sys(long nr, u64 a, u64 b, u64 c, u64 d, u64 e, u64 f)
{
	register long x8 __asm__("x8") = nr;
	register u64 x0 __asm__("x0") = a, x1 __asm__("x1") = b, x2 __asm__("x2") = c;
	register u64 x3 __asm__("x3") = d, x4 __asm__("x4") = e, x5 __asm__("x5") = f;
	__asm__ volatile("svc #0" : "+r"(x0) : "r"(x8), "r"(x1), "r"(x2), "r"(x3), "r"(x4), "r"(x5) : "memory");
	return (s64)x0;
}

// (the compiler may call these for what the code below does with structures)
void *memset(void *to, int c, u64 n) { u8 *p = to; while (n--) *p++ = (u8)c; return to; }
void *memcpy(void *to, const void *from, u64 n) { u8 *p = to; const u8 *q = from; while (n--) *p++ = *q++; return to; }

// ---- output ----

static char out[4096];
static u64 used;
static int failed;

static void flush(void) { if (used) sys(SYS_write, 1, (u64)out, used, 0, 0, 0); used = 0; }
static void put(const char *s) { while (*s) { if (used == sizeof out) flush(); out[used++] = *s++; } }
static void put_number(s64 n)
{
	char digits[24];
	int i = 0;
	u64 v = n < 0 ? -(u64)n : (u64)n;
	do digits[i++] = (char)('0' + v % 10); while (v /= 10);
	if (n < 0) put("-");
	while (i) { char c[2] = { digits[--i], 0 }; put(c); }
}
static void put_hex(u64 v)
{
	char c[2] = { 0, 0 };
	put("0x");
	for (int shift = 60, any = 0; shift >= 0; shift -= 4) {
		int d = (int)(v >> shift) & 15;
		if (!d && !any && shift) continue;
		any = 1;
		c[0] = "0123456789abcdef"[d];
		put(c);
	}
}
static void check(int ok, const char *what) { if (!ok) failed = 1; put(ok ? "ok: " : "FAIL: "); put(what); }
static void end(void) { put("\n"); flush(); }

static int same(const char *a, const char *b) { while (*a && *a == *b) a++, b++; return *a == *b; }
static s64 number(const char *s) { s64 n = 0; while (*s >= '0' && *s <= '9') n = n * 10 + (*s++ - '0'); return n; }

// ---- the vDSO: an ELF shared object, read as a C library reads it ----

#define AT_NULL 0
#define AT_SYSINFO_EHDR 33
#define PT_LOAD 1
#define PT_DYNAMIC 2
#define DT_HASH 4
#define DT_STRTAB 5
#define DT_SYMTAB 6
#define DT_VERSYM 0x6ffffff0
#define DT_VERDEF 0x6ffffffc
#define EM_AARCH64 183
#define ET_DYN 3

struct ehdr { u8 ident[16]; u16 type, machine; u32 version; u64 entry, phoff, shoff; u32 flags; u16 ehsize, phentsize, phnum, shentsize, shnum, shstrndx; };
struct phdr { u32 type, flags; u64 offset, vaddr, paddr, filesz, memsz, align; };
struct dyn { s64 tag; u64 value; };
struct sym { u32 name; u8 info, other; u16 shndx; u64 value, size; };
struct verdef { u16 version, flags, ndx, cnt; u32 hash, aux, next; };
struct verdaux { u32 name, next; };

static u64 vdso_base;
static const struct sym *vdso_syms;
static const char *vdso_strings;
static const u32 *vdso_hash;
static const u16 *vdso_versym;
static const struct verdef *vdso_verdef;

static int vdso_open(u64 at)
{
	const struct ehdr *e = (const struct ehdr *)at;
	const struct phdr *p = (const struct phdr *)(at + e->phoff);
	const struct dyn *dynamic = 0;
	int loaded = 0;
	if (e->ident[0] != 0x7f || e->ident[1] != 'E' || e->ident[2] != 'L' || e->ident[3] != 'F' || e->machine != EM_AARCH64 || e->type != ET_DYN) return 0;
	for (int i = 0; i < e->phnum; i++, p = (const struct phdr *)((const u8 *)p + e->phentsize)) {
		if (p->type == PT_LOAD && !loaded) { vdso_base = at + p->offset - p->vaddr; loaded = 1; }
		if (p->type == PT_DYNAMIC) dynamic = (const struct dyn *)(at + p->offset);
	}
	if (!loaded || !dynamic) return 0;
	for (; dynamic->tag; dynamic++) {
		u64 where = vdso_base + dynamic->value;
		switch (dynamic->tag) {
		case DT_SYMTAB: vdso_syms = (const struct sym *)where; break;
		case DT_STRTAB: vdso_strings = (const char *)where; break;
		case DT_HASH: vdso_hash = (const u32 *)where; break;
		case DT_VERSYM: vdso_versym = (const u16 *)where; break;
		case DT_VERDEF: vdso_verdef = (const struct verdef *)where; break;
		}
	}
	// (musl reads the symbols by the System V hash table alone, and both libraries ask for the version)
	return vdso_syms && vdso_strings && vdso_hash && vdso_versym && vdso_verdef;
}

static int vdso_version_is(u16 index, const char *version)
{
	const struct verdef *d = vdso_verdef;
	for (;; d = (const struct verdef *)((const u8 *)d + d->next)) {
		if (!(d->flags & 1) && (d->ndx & 0x7fff) == (index & 0x7fff)) {
			const struct verdaux *aux = (const struct verdaux *)((const u8 *)d + d->aux);
			return same(vdso_strings + aux->name, version);
		}
		if (!d->next) return 0;
	}
}

static void *vdso_symbol(const char *name, const char *version)
{
	u32 count = vdso_hash[1];
	for (u32 i = 0; i < count; i++) {
		const struct sym *s = &vdso_syms[i];
		if (!s->shndx || (s->info & 15) != 2 /* a function */ || (s->info >> 4) != 1 /* global */) continue;
		if (same(vdso_strings + s->name, name) && vdso_version_is(vdso_versym[i], version)) return (void *)(vdso_base + s->value);
	}
	return 0;
}

static int (*v_clock_gettime)(int, struct timespec *);
static int (*v_gettimeofday)(struct timeval *, void *);
static int (*v_clock_getres)(int, struct timespec *);

// ---- the clocks ----

static const struct { int id; const char *name; } clocks[] = {
	{ 1, "CLOCK_MONOTONIC" }, { 0, "CLOCK_REALTIME" }, { 7, "CLOCK_BOOTTIME" }, { 4, "CLOCK_MONOTONIC_RAW" }, { 11, "CLOCK_TAI" },
	{ 6, "CLOCK_MONOTONIC_COARSE" }, { 5, "CLOCK_REALTIME_COARSE" },
};
#define CLOCKS (int)(sizeof clocks / sizeof clocks[0])

static s64 ns(const struct timespec *t) { return t->tv_sec * 1000000000 + t->tv_nsec; }
static s64 by_call(int clock) { struct timespec t; return sys(SYS_clock_gettime, (u64)clock, (u64)&t, 0, 0, 0, 0) ? -1 : ns(&t); }
static s64 by_vdso(int clock) { struct timespec t; return v_clock_gettime(clock, &t) ? -1 : ns(&t); }

// Processes that read the monotonic clock at the same time, on whatever CPUs the kernel runs them: a read is no
// earlier than any read that had finished before it began (what the others saw is in a page they share)
struct shared { s64 latest; s64 reads, backwards; int stop; };

static void reader(struct shared *s)
{
	s64 n = 0, back = 0;
	while (!__atomic_load_n(&s->stop, __ATOMIC_RELAXED)) {
		s64 seen = __atomic_load_n(&s->latest, __ATOMIC_SEQ_CST);
		s64 now = (n & 7) == 7 ? by_call(1) : by_vdso(1);
		if (now < seen) back++;
		while (seen < now && !__atomic_compare_exchange_n(&s->latest, &seen, now, 0, __ATOMIC_SEQ_CST, __ATOMIC_SEQ_CST)) { }
		n++;
	}
	__atomic_fetch_add(&s->reads, n, __ATOMIC_SEQ_CST);
	__atomic_fetch_add(&s->backwards, back, __ATOMIC_SEQ_CST);
}

// seccomp's filter (linux/filter.h, linux/seccomp.h), for the last part
struct sock_filter { u16 code; u8 jt, jf; u32 k; };
struct sock_fprog { u16 len; struct sock_filter *filter; };
#define PR_SET_SECCOMP 22
#define PR_SET_NO_NEW_PRIVS 38
#define SECCOMP_MODE_FILTER 2
#define EXDEV 18

static int main(int argc, char **argv, u64 *auxv)
{
	s64 length = (argc > 1 ? number(argv[1]) : 300) * 1000000;
	int processes = argc > 2 ? (int)number(argv[2]) : 4;
	u64 at = 0;

	for (; auxv[0] != AT_NULL; auxv += 2)
		if (auxv[0] == AT_SYSINFO_EHDR) at = auxv[1];
	check(at != 0, "AT_SYSINFO_EHDR is "); put_hex(at); end();
	if (!at) goto done;
	check(vdso_open(at), "an ELF shared object of AArch64 is there, with its symbols by the System V hash table and by version"); end();
	if (failed) goto done;
	v_clock_gettime = vdso_symbol("__kernel_clock_gettime", "LINUX_2.6.39");
	v_gettimeofday = vdso_symbol("__kernel_gettimeofday", "LINUX_2.6.39");
	v_clock_getres = vdso_symbol("__kernel_clock_getres", "LINUX_2.6.39");
	check(v_clock_gettime && v_gettimeofday && v_clock_getres, "__kernel_clock_gettime, __kernel_gettimeofday and __kernel_clock_getres of the version LINUX_2.6.39"); end();
	if (failed) goto done;

	// Each clock by the vDSO between two reads by the system call, and the other way round
	{
		s64 stop = by_call(1) + length, rounds = 0, wrong[CLOCKS], worst[CLOCKS];
		for (int i = 0; i < CLOCKS; i++) wrong[i] = worst[i] = 0;
		do {
			for (int i = 0; i < CLOCKS; i++) {
				s64 a = by_call(clocks[i].id), b = by_vdso(clocks[i].id), c = by_call(clocks[i].id), d = by_vdso(clocks[i].id);
				if (!(a >= 0 && a <= b && b <= c && c <= d)) {
					s64 by = a > b ? a - b : b > c ? b - c : c - d;
					wrong[i]++;
					if (by > worst[i]) worst[i] = by;
				}
			}
			rounds++;
		} while (by_call(1) < stop);
		for (int i = 0; i < CLOCKS; i++) {
			check(wrong[i] == 0, clocks[i].name); put(": the vDSO's reads and the system call's are in order, "); put_number(rounds); put(" rounds");
			if (wrong[i]) { put(" ("); put_number(wrong[i]); put(" out of order, by up to "); put_number(worst[i]); put(" ns)"); }
			end();
		}
	}

	// gettimeofday is the realtime clock's, and the resolutions are the system call's
	{
		struct timeval tv = { 0, 0 };
		struct timespec lib, call;
		s64 a = by_call(0), us, c;
		int r = v_gettimeofday(&tv, 0), agree = 1;
		c = by_call(0);
		us = tv.tv_sec * 1000000 + tv.tv_usec;
		check(r == 0 && a / 1000 <= us && us <= c / 1000, "gettimeofday is between two reads of CLOCK_REALTIME"); end();
		for (int i = 0; i < CLOCKS; i++)
			if (v_clock_getres(clocks[i].id, &lib) || sys(SYS_clock_getres, (u64)clocks[i].id, (u64)&call, 0, 0, 0, 0) || ns(&lib) != ns(&call)) agree = 0;
		check(agree, "clock_getres is the system call's for every clock"); end();
	}

	// Several processes at the same time
	if (processes > 0) {
		struct shared *s = (struct shared *)sys(SYS_mmap, 0, 4096, 3 /* read, write */, 0x21 /* shared, anonymous */, (u64)-1, 0);
		s64 stop;
		int started = 0;
		if ((u64)s >= (u64)-4095) { check(0, "no page to share"); end(); goto done; }
		for (int i = 0; i < processes; i++) {
			s64 pid = sys(SYS_clone, 17 /* SIGCHLD */, 0, 0, 0, 0, 0);
			if (pid == 0) { reader(s); sys(SYS_exit_group, 0, 0, 0, 0, 0, 0); }
			if (pid > 0) started++;
		}
		stop = by_call(1) + length;
		while (by_call(1) < stop) { }
		__atomic_store_n(&s->stop, 1, __ATOMIC_SEQ_CST);
		for (int i = 0; i < started; i++) sys(SYS_wait4, (u64)-1, 0, 0, 0, 0, 0);
		check(started == processes && s->backwards == 0 && s->reads > 0, ""); put_number(started); put(" processes read CLOCK_MONOTONIC at the same time: ");
		put_number(s->reads); put(" reads, "); put_number(s->backwards); put(" earlier than one before"); end();
		sys(SYS_munmap, (u64)s, 4096, 0, 0, 0, 0);
	}

	// And without a system call: the kernel refuses clock_gettime and gettimeofday from here on, and the vDSO still
	// tells the time
	{
		struct sock_filter filter[] = {
			{ 0x20, 0, 0, 0 },                       // load the system call's number
			{ 0x15, 2, 0, SYS_clock_gettime },       // clock_gettime: refuse
			{ 0x15, 1, 0, SYS_gettimeofday },        // gettimeofday: refuse
			{ 0x06, 0, 0, 0x7fff0000 },              // allow
			{ 0x06, 0, 0, 0x00050000 | EXDEV },      // fail with EXDEV
		};
		struct sock_fprog program = { 5, filter };
		struct timespec t;
		struct timeval tv = { 0, 0 };
		if (sys(SYS_prctl, PR_SET_NO_NEW_PRIVS, 1, 0, 0, 0, 0) || sys(SYS_prctl, PR_SET_SECCOMP, SECCOMP_MODE_FILTER, (u64)&program, 0, 0, 0)) {
			put("skipped: the kernel takes no seccomp filter, so it is not shown that no system call is made"); end();
			goto done;
		}
		check(sys(SYS_clock_gettime, 1, (u64)&t, 0, 0, 0, 0) == -EXDEV, "the system call clock_gettime is refused now"); end();
		for (int i = 0; i < CLOCKS; i++) {
			check(v_clock_gettime(clocks[i].id, &t) == 0 && ns(&t) > 0, clocks[i].name); put(" without a system call"); end();
		}
		check(v_gettimeofday(&tv, 0) == 0 && tv.tv_sec > 0, "gettimeofday without a system call"); end();
		// (a thread's own clock is the kernel's alone, as on any Linux: the vDSO makes the system call for it)
		check(v_clock_gettime(3 /* CLOCK_THREAD_CPUTIME_ID */, &t) == -EXDEV, "CLOCK_THREAD_CPUTIME_ID is a system call still"); end();
	}

done:
	put(failed ? "vdsotest: FAILED\n" : "vdsotest: passed\n");
	flush();
	return failed;
}

// The entry: the stack has argc, argv, the environment and the auxiliary vector
__attribute__((used)) static void start(u64 *stack)
{
	int argc = (int)stack[0];
	char **argv = (char **)(stack + 1);
	u64 *p = stack + 1 + argc + 1;
	while (*p) p++;
	sys(SYS_exit_group, (u64)main(argc, argv, p + 1), 0, 0, 0, 0, 0);
	for (;;) { }
}

__asm__(".text\n.global _start\n.type _start, %function\n_start:\n\tmov x29, #0\n\tmov x30, #0\n\tmov x0, sp\n\tand sp, x0, #-16\n\tb start\n");

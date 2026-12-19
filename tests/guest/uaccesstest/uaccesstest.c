// SPDX-License-Identifier: MIT
// The kernel's reads of strings in user memory, checked in the guest (tests/Rulidot.Test, UaccessTests): what a
// program sees of strncpy_from_user() (a symlink's target, a path, a task's name) and of strnlen_user() (the type of
// a mount, and execve()'s arguments and environment, whose lengths the kernel measures twice), for strings at every
// alignment, across pages, and before a page that cannot be read; while another thread takes that page away and gives
// it back, or changes the string; and after a fork, whose pages are copied on write. The kernel reads user memory
// through its own walk of the page tables (kernel/patches, 0013 and 0014: a page at a time); none of this may differ
// from what Linux answers anywhere.
//
// It uses no C library: what is checked is the kernel's part, with nothing in between, and the program is then
// built by a compiler alone, for any guest (eng/build-guest-uaccesstest.sh; static, AArch64).
//
//   uaccesstest [ROUNDS]    how many system calls race with the other thread in each race (default 2000)
// A line "ok: ..." or "FAIL: ..." for each thing checked, then "uaccesstest: passed" or "uaccesstest: FAILED"; the
// exit status is 0 or 1. It writes /tmp/uaccesstest-*.

typedef unsigned long u64;
typedef long s64;
typedef unsigned int u32;
typedef unsigned char u8;

// ---- system calls (arm64's numbers) ----

#define SYS_unlinkat 35
#define SYS_symlinkat 36
#define SYS_mount 40
#define SYS_write 64
#define SYS_readlinkat 78
#define SYS_newfstatat 79
#define SYS_exit 93
#define SYS_exit_group 94
#define SYS_sched_yield 124
#define SYS_prctl 167
#define SYS_munmap 215
#define SYS_clone 220
#define SYS_execve 221
#define SYS_mmap 222
#define SYS_mprotect 226
#define SYS_wait4 260

#define AT_FDCWD (-100)
#define PROT_NONE 0
#define PROT_RW 3
#define MAP_PRIVATE 2
#define MAP_ANONYMOUS 0x20
#define PR_SET_NAME 15
#define PR_GET_NAME 16
#define SIGCHLD 17
#define CLONE_THREAD_FLAGS 0x50f00 /* CLONE_VM | CLONE_FS | CLONE_FILES | CLONE_SIGHAND | CLONE_THREAD | CLONE_SYSVSEM */

#define E2BIG 7
#define ENOENT 2
#define EFAULT 14
#define EINVAL 22
#define ENAMETOOLONG 36

#define PAGE 4096L
#define PATH_MAX 4096L
#define MAX_ARG_STRLEN (32 * PAGE)

static s64 sys(long nr, u64 a, u64 b, u64 c, u64 d, u64 e, u64 f)
{
	register long x8 __asm__("x8") = nr;
	register u64 x0 __asm__("x0") = a, x1 __asm__("x1") = b, x2 __asm__("x2") = c;
	register u64 x3 __asm__("x3") = d, x4 __asm__("x4") = e, x5 __asm__("x5") = f;
	__asm__ volatile("svc #0" : "+r"(x0) : "r"(x8), "r"(x1), "r"(x2), "r"(x3), "r"(x4), "r"(x5) : "memory");
	return (s64)x0;
}

// (the compiler may call these for what the code below does with arrays)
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
static void check(int ok, const char *what) { if (!ok) failed = 1; put(ok ? "ok: " : "FAIL: "); put(what); }
static void end(void) { put("\n"); flush(); }

// A case that went wrong, said once each (and at most 40 of them): what, the string's length and where it starts in
// its page, and what came back
static int wrong, said;
static void bad(const char *what, s64 len, u64 at, s64 got, s64 want)
{
	wrong++;
	failed = 1;
	if (said++ >= 40) return;
	put("FAIL: "); put(what); put(": length "); put_number(len); put(" at "); put_number((s64)(at % PAGE));
	put(" of its page: "); put_number(got); put(", not "); put_number(want); end();
}

static u64 parse(const char **s) { u64 n = 0; while (**s >= '0' && **s <= '9') n = n * 10 + (u64)(*(*s)++ - '0'); return n; }
static u64 length(const char *s) { u64 n = 0; while (s[n]) n++; return n; }
static int same(const char *a, const char *b) { while (*a && *a == *b) a++, b++; return *a == *b; }

// ---- memory: pages that may be read, then a guard page that may not ----

static u8 *map(u64 bytes)
{
	s64 p = sys(SYS_mmap, 0, bytes, PROT_RW, MAP_PRIVATE | MAP_ANONYMOUS, (u64)-1, 0);
	if (p < 0 && p > -4096) { put("FAIL: mmap\n"); flush(); sys(SYS_exit_group, 1, 0, 0, 0, 0, 0); }
	return (u8 *)p;
}

struct region { u8 *base, *guard; };

// @pages readable pages, then the guard
static struct region region(u64 pages)
{
	struct region r;
	r.base = map((pages + 1) * PAGE);
	r.guard = r.base + pages * PAGE;
	sys(SYS_mprotect, (u64)r.guard, PAGE, PROT_NONE, 0, 0, 0);
	return r;
}

static void release(struct region r) { sys(SYS_munmap, (u64)r.base, (u64)(r.guard - r.base) + PAGE, 0, 0, 0, 0); }

// The string of a seed: never NUL, never '/'
static u8 pattern(u64 i, u64 seed) { return (u8)('a' + (i * 7 + seed * 3) % 26); }

// @len bytes of a seed's string at @at, then a NUL (if @nul); what is around it is not NUL either
static void write_string(struct region r, u8 *at, u64 len, u64 seed, int nul)
{
	for (u8 *p = r.base; p < r.guard; p++) *p = 'Q';
	for (u64 i = 0; i < len; i++) at[i] = pattern(i, seed);
	if (nul) at[len] = 0;
}

static int is_pattern(const u8 *s, u64 len, u64 seed)
{
	for (u64 i = 0; i < len; i++) if (s[i] != pattern(i, seed)) return 0;
	return 1;
}

// Where the cases put a string of @len bytes (and its NUL, if it has one) in a region of 3 pages: at each of the
// first 16 bytes of a page; so that its last byte is the last before the guard; so that it goes on into the next
// page after 1 to 9 bytes; and with no NUL, so that it runs into the guard (the last of the list: @into_guard)
static int places(struct region r, u64 len, u8 **at, int *into_guard)
{
	int n = 0;
	for (u64 o = 0; o < 16; o++)
		if (2 * PAGE - o >= len + 1) at[n++] = r.base + PAGE + o;
	if (3 * PAGE >= len + 1) at[n++] = r.guard - len - 1;
	for (u64 k = 1; k <= 9; k++)
		if (PAGE + k >= len + 1) at[n++] = r.base + 2 * PAGE - k;
	*into_guard = -1;
	if (len && len <= 3 * PAGE) { *into_guard = n; at[n++] = r.guard - len; }
	return n;
}

static const u64 lengths[] = {
	0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 23, 24, 25, 31, 32, 33, 39, 40, 41,
	63, 64, 65, 127, 128, 129, 223, 224, 225, 255, 256, 257, 1000, 2047, 2048, 2049, 4000, 4087, 4088, 4089, 4090,
	4091, 4092, 4093, 4094, 4095, 4096, 4097, 4103, 4104, 5000, 8191, 8192, 8193,
};
#define LENGTHS (sizeof lengths / sizeof lengths[0])

// ---- strncpy_from_user(): a symlink's target, a path ----

static const char link_path[] = "/tmp/uaccesstest-link";
static u8 back[2 * PATH_MAX];

// symlinkat() with the target @s, and readlinkat() of the link: 0 and *got its target's length, or the error
static s64 symlink_with(const u8 *s, const char *path, s64 *got)
{
	sys(SYS_unlinkat, (u64)AT_FDCWD, (u64)path, 0, 0, 0, 0);
	s64 r = sys(SYS_symlinkat, (u64)s, (u64)AT_FDCWD, (u64)path, 0, 0, 0);
	if (r == 0) *got = sys(SYS_readlinkat, (u64)AT_FDCWD, (u64)path, (u64)back, sizeof back, 0, 0);
	return r;
}

static void symlink_targets(struct region r)
{
	int cases = 0;
	wrong = 0;
	for (u64 l = 0; l < LENGTHS; l++) {
		u64 len = lengths[l];
		u8 *at[32];
		int guard, n = places(r, len, at, &guard);
		for (int i = 0; i < n; i++) {
			int nul = i != guard;
			u64 seed = len + (u64)i;
			s64 want, got = -1;
			write_string(r, at[i], len, seed, nul);
			// Linux's answers: the target with its length, or none (ENOENT), or too long for a path, or a fault
			if (nul) want = len == 0 ? -ENOENT : len < PATH_MAX ? 0 : -ENAMETOOLONG;
			else want = (u64)(r.guard - at[i]) >= PATH_MAX ? -ENAMETOOLONG : -EFAULT;
			s64 result = symlink_with(at[i], link_path, &got);
			cases++;
			if (result != want) bad("symlinkat", len, (u64)at[i], result, want);
			else if (result == 0 && (got != (s64)len || !is_pattern(back, len, seed))) bad("the target read back", len, (u64)at[i], got, (s64)len);
		}
	}
	sys(SYS_unlinkat, (u64)AT_FDCWD, (u64)link_path, 0, 0, 0, 0);
	check(!wrong, "symlink targets of 0 to 8,193 bytes at 16 alignments, across pages and before a page that cannot be read: ");
	put_number(cases); put(" cases"); end();
}

// newfstatat() of "/" written with @len slashes, as the paths of a program are read: found, or a fault
static void paths(struct region r)
{
	int cases = 0;
	wrong = 0;
	for (u64 len = 1; len <= 40; len++) {
		u8 *at[32];
		int guard, n = places(r, len, at, &guard);
		for (int i = 0; i < n; i++) {
			u64 st[16];
			for (u8 *p = r.base; p < r.guard; p++) *p = '/';
			if (i != guard) at[i][len] = 0;
			s64 want = i != guard ? 0 : -EFAULT;
			s64 result = sys(SYS_newfstatat, (u64)AT_FDCWD, (u64)at[i], (u64)st, 0, 0, 0);
			cases++;
			if (result != want) bad("newfstatat", (s64)len, (u64)at[i], result, want);
		}
	}
	check(!wrong, "paths of 1 to 40 bytes: "); put_number(cases); put(" cases"); end();
}

// ---- strncpy_from_user() with a short limit: a task's name, 15 bytes and its NUL ----

#define COMM 15

static void task_names(struct region r)
{
	int cases = 0;
	wrong = 0;
	for (u64 len = 0; len <= 24; len++) {
		u8 *at[32];
		int guard, n = places(r, len, at, &guard);
		for (int i = 0; i < n; i++) {
			u8 name[32];
			u64 seed = len * 5 + (u64)i;
			u64 kept = len < COMM ? len : COMM;
			write_string(r, at[i], len, seed, i != guard);
			// No more than 15 bytes are read: a name that runs into the guard after them is a name
			s64 want = i != guard || len >= COMM ? 0 : -EFAULT;
			s64 result = sys(SYS_prctl, PR_SET_NAME, (u64)at[i], 0, 0, 0, 0);
			cases++;
			if (result != want) { bad("prctl(PR_SET_NAME)", (s64)len, (u64)at[i], result, want); continue; }
			if (result) continue;
			memset(name, 0xff, sizeof name);
			sys(SYS_prctl, PR_GET_NAME, (u64)name, 0, 0, 0, 0);
			if (length((const char *)name) != kept || !is_pattern(name, kept, seed))
				bad("the name read back", (s64)len, (u64)at[i], (s64)length((const char *)name), (s64)kept);
		}
	}
	sys(SYS_prctl, PR_SET_NAME, (u64)"uaccesstest", 0, 0, 0, 0);
	check(!wrong, "task names of 0 to 24 bytes, read to 15: "); put_number(cases); put(" cases"); end();
}

// ---- strnlen_user(): a mount's type, a string of at most 4,096 bytes with its NUL ----

static const char no_dir[] = "/tmp/uaccesstest-not-there";

// mount(2) measures its type with strnlen_user() (strndup_user()) before it looks for the directory: a type that
// was read is answered with the directory's ENOENT, one longer than a page with EINVAL, one that faults with EFAULT
static s64 mount_type(const u8 *type) { return sys(SYS_mount, 0, (u64)no_dir, (u64)type, 0, 0, 0); }

static void mount_types(struct region r)
{
	int cases = 0;
	wrong = 0;
	for (u64 l = 0; l < LENGTHS; l++) {
		u64 len = lengths[l];
		u8 *at[32];
		int guard, n = places(r, len, at, &guard);
		for (int i = 0; i < n; i++) {
			u64 readable = (u64)(r.guard - at[i]);
			s64 want;
			write_string(r, at[i], len, len, i != guard);
			if (i != guard) want = len + 1 <= PATH_MAX ? -ENOENT : -EINVAL;
			else if (readable < PATH_MAX - 8) want = -EFAULT;
			else continue; // (whether the words past the limit that it reads reach the guard: Linux's to say)
			s64 result = mount_type(at[i]);
			cases++;
			if (result != want) bad("mount(2)'s type", (s64)len, (u64)at[i], result, want);
		}
	}
	check(!wrong, "mount types of 0 to 8,193 bytes at 16 alignments, across pages and before a page that cannot be read: ");
	put_number(cases); put(" cases"); end();
}

// ---- strnlen_user(): execve()'s arguments and environment ----

// The strings that a run of the program is given, and in the run, its check of them: the arguments "child", a list
// of the lengths of the strings that follow, then the strings; the environment's strings are listed after a ';'.
// Each is its seed's string (the arguments' seeds are their indexes, the environment's 1000 and up).

static char spec[8192];
static u64 spec_used;
static void spec_put(const char *s) { while (*s && spec_used < sizeof spec - 1) spec[spec_used++] = *s++; spec[spec_used] = 0; }
static void spec_number(u64 n) { char d[24]; int i = 0; do d[i++] = (char)('0' + n % 10); while (n /= 10); while (i) { char c[2] = { d[--i], 0 }; spec_put(c); } }

static int child_check(int argc, char **argv, char **envp)
{
	const char *s = argv[2];
	u64 args = 0, envs = 0;
	int ok = 1;
	for (;;) {
		u64 want = parse(&s);
		if (3 + args >= (u64)argc) { put("FAIL: fewer arguments than listed\n"); ok = 0; break; }
		const char *a = argv[3 + args];
		if (length(a) != want || !is_pattern((const u8 *)a, want, args)) {
			put("FAIL: argument "); put_number((s64)args); put(" has "); put_number((s64)length(a)); put(" bytes, not "); put_number((s64)want); put("\n");
			ok = 0;
		}
		args++;
		if (*s != ',') break;
		s++;
	}
	if (3 + args != (u64)argc) { put("FAIL: more arguments than listed\n"); ok = 0; }
	if (*s == ';') {
		s++;
		for (;;) {
			u64 want = parse(&s);
			if (!envp[envs]) { put("FAIL: fewer environment strings than listed\n"); ok = 0; break; }
			const char *e = envp[envs];
			if (length(e) != want || !is_pattern((const u8 *)e, want, 1000 + envs)) {
				put("FAIL: environment string "); put_number((s64)envs); put(" has "); put_number((s64)length(e)); put(" bytes, not "); put_number((s64)want); put("\n");
				ok = 0;
			}
			envs++;
			if (*s != ',') break;
			s++;
		}
		if (ok && envp[envs]) { put("FAIL: more environment strings than listed\n"); ok = 0; }
	}
	flush();
	return ok ? 0 : 1;
}

static const char self[] = "/proc/self/exe";
static const char child_word[] = "child";

// A run of the program with these strings, which checks them: its exit status (0: all as they were given), or the
// error of execve()
static s64 run_child(char **argv, char **envp)
{
	flush();
	s64 pid = sys(SYS_clone, SIGCHLD, 0, 0, 0, 0, 0);
	if (pid == 0) {
		s64 e = sys(SYS_execve, (u64)self, (u64)argv, (u64)envp, 0, 0, 0);
		put("FAIL: execve "); put_number(e); end();
		sys(SYS_exit_group, 2, 0, 0, 0, 0, 0);
	}
	int status = 0;
	sys(SYS_wait4, (u64)pid, (u64)&status, 0, 0, 0, 0);
	return (status >> 8) & 0xff;
}

#define STRINGS 128

static void exec_strings(void)
{
	static const u64 exec_lengths[] = { 0, 1, 7, 8, 9, 15, 16, 17, 255, 256, 4089, 4095, 4096, 4097, 8192, 32768 };
	char *argv[STRINGS + 4], *envp[STRINGS + 1];
	struct region regions[STRINGS];
	int args = 0, envs = 0, used_regions = 0;
	char *as[STRINGS], *es[STRINGS];
	u64 alen[STRINGS], elen[STRINGS];

	// Each length: ending at a guard, at a page's start and 1, 3 and 7 bytes into it, and going on into the next page
	// after 1, 8 and 9 bytes; the arguments and the environment in turns
	for (u64 l = 0; l < sizeof exec_lengths / sizeof exec_lengths[0]; l++) {
		u64 len = exec_lengths[l];
		for (int place = 0; place < 8; place++) {
			u64 pages = (len + 1 + 9) / PAGE + 2;
			struct region r = region(pages);
			u8 *at;
			static const u64 into[] = { 0, 1, 3, 7 }, cross[] = { 1, 8, 9 };
			if (place == 0) at = r.guard - len - 1;
			else if (place < 5) at = r.base + PAGE + into[place - 1];
			else at = r.base + PAGE - cross[place - 5];
			int env = (int)((l * 8 + (u64)place) & 1);
			u64 seed = env ? 1000 + (u64)envs : (u64)args;
			for (u64 i = 0; i < len; i++) at[i] = pattern(i, seed);
			at[len] = 0;
			if (env) { es[envs] = (char *)at; elen[envs++] = len; }
			else { as[args] = (char *)at; alen[args++] = len; }
			regions[used_regions++] = r;
		}
	}
	spec_used = 0;
	for (int i = 0; i < args; i++) { if (i) spec_put(","); spec_number(alen[i]); }
	spec_put(";");
	for (int i = 0; i < envs; i++) { if (i) spec_put(","); spec_number(elen[i]); }
	argv[0] = (char *)self;
	argv[1] = (char *)child_word;
	argv[2] = spec;
	for (int i = 0; i < args; i++) argv[3 + i] = as[i];
	argv[3 + args] = 0;
	for (int i = 0; i < envs; i++) envp[i] = es[i];
	envp[envs] = 0;
	s64 status = run_child(argv, envp);
	check(status == 0, "execve() arguments and environment of 0 to 32,768 bytes, at a page's start and 1, 3 and 7 bytes into it, across pages and before a page that cannot be read: ");
	put_number(args); put(" and "); put_number(envs); put(" strings"); end();
	for (int i = 0; i < used_regions; i++) release(regions[i]);
}

static void exec_faults(void)
{
	struct region r = region(2);
	char *argv[4] = { (char *)self, (char *)child_word, 0, 0 }, *envp[2] = { 0, 0 };
	char empty[] = "";
	wrong = 0;
	// An argument, then an environment string, that runs into the guard: nothing runs, and execve() says EFAULT
	for (u64 len = 1; len <= 24; len++) {
		u8 *at = r.guard - len;
		write_string(r, at, len, len, 0);
		argv[2] = (char *)at;
		envp[0] = 0;
		s64 e = sys(SYS_execve, (u64)self, (u64)argv, (u64)envp, 0, 0, 0);
		if (e != -EFAULT) bad("execve() with an argument into the guard", (s64)len, (u64)at, e, -EFAULT);
		argv[2] = empty;
		envp[0] = (char *)at;
		e = sys(SYS_execve, (u64)self, (u64)argv, (u64)envp, 0, 0, 0);
		if (e != -EFAULT) bad("execve() with an environment string into the guard", (s64)len, (u64)at, e, -EFAULT);
	}
	release(r);
	check(!wrong, "execve() with a string that runs into a page that cannot be read: EFAULT, 48 cases"); end();

	// An argument one byte longer than the longest (MAX_ARG_STRLEN with its NUL), and the longest
	r = region((u64)MAX_ARG_STRLEN / PAGE + 2);
	u8 *at = r.base + 1;
	write_string(r, at, MAX_ARG_STRLEN, 0, 1);
	argv[2] = (char *)at;
	envp[0] = 0;
	s64 e = sys(SYS_execve, (u64)self, (u64)argv, (u64)envp, 0, 0, 0);
	check(e == -E2BIG, "execve() with an argument of 131,072 bytes: E2BIG"); end();
	at[MAX_ARG_STRLEN - 1] = 0;
	spec_used = 0;
	spec_number(MAX_ARG_STRLEN - 1);
	char *long_argv[] = { (char *)self, (char *)child_word, spec, (char *)at, 0 };
	char *no_env[] = { 0 };
	check(run_child(long_argv, no_env) == 0, "execve() with an argument of 131,071 bytes"); end();
	release(r);
}

// ---- races: another thread takes the page away, or changes the string, while the kernel reads it ----

static volatile int stop, stopped;
static volatile u64 races;

// A thread of this process that runs @fn(@arg) on a stack of its own (which it may still be on after it said that it
// stopped), then ends
static void thread(void (*fn)(void *), void *arg)
{
	u8 *stack_top = map(64 * 1024) + 64 * 1024;
	register long x8 __asm__("x8") = SYS_clone;
	register u64 x0 __asm__("x0") = CLONE_THREAD_FLAGS;
	register u64 x1 __asm__("x1") = (u64)stack_top;
	register u64 x2 __asm__("x2") = 0, x3 __asm__("x3") = 0, x4 __asm__("x4") = 0;
	register u64 x9 __asm__("x9") = (u64)fn, x10 __asm__("x10") = (u64)arg;
	__asm__ volatile(
		"svc #0\n"
		"cbnz x0, 1f\n"
		"mov x0, x10\n"
		"blr x9\n"
		"mov x8, #93\n" // exit (the thread alone)
		"mov x0, #0\n"
		"svc #0\n"
		"1:\n"
		: "+r"(x0) : "r"(x8), "r"(x1), "r"(x2), "r"(x3), "r"(x4), "r"(x9), "r"(x10) : "memory", "x30");
}

static void join(void) { stop = 1; while (!stopped) sys(SYS_sched_yield, 0, 0, 0, 0, 0, 0); stop = 0; stopped = 0; }

static void toggle(void *arg)
{
	u8 *page = arg;
	while (!stop) {
		sys(SYS_mprotect, (u64)page, PAGE, PROT_NONE, 0, 0, 0);
		races = races + 1;
		sys(SYS_mprotect, (u64)page, PAGE, PROT_RW, 0, 0, 0);
	}
	stopped = 1;
}

static void flip(void *arg)
{
	volatile u8 *p = arg;
	while (!stop) { *p = 0; races = races + 1; *p = 'x'; }
	*p = 'x';
	stopped = 1;
}

static void race_protection(int rounds)
{
	// A string of 100 bytes whose last 50 are on the page that the other thread takes away and gives back: the
	// whole string or a fault, never a part of it; the same for a name whose first 8 bytes are there, and a mount type
	struct region r = region(3);
	u8 *page = r.base + PAGE, *s = page - 50, *name = page + PAGE - 8;
	int copied = 0, faulted = 0;
	wrong = 0;
	write_string(r, s, 100, 7, 1);
	for (u64 i = 0; i < COMM; i++) name[i] = pattern(i, 9);
	name[COMM] = 0;
	races = 0;
	thread(toggle, page);
	for (int i = 0; i < rounds; i++) {
		s64 got = -1, result = symlink_with(s, link_path, &got);
		if (result == 0 && got == 100 && is_pattern(back, 100, 7)) copied++;
		else if (result == -EFAULT) faulted++;
		else bad("symlinkat while the page goes and comes", 100, (u64)s, result == 0 ? got : result, 100);
		result = sys(SYS_prctl, PR_SET_NAME, (u64)name, 0, 0, 0, 0);
		if (result == 0) {
			u8 back_name[32];
			sys(SYS_prctl, PR_GET_NAME, (u64)back_name, 0, 0, 0, 0);
			if (length((const char *)back_name) != COMM || !is_pattern(back_name, COMM, 9))
				bad("a name while the page goes and comes", COMM, (u64)name, (s64)length((const char *)back_name), COMM);
		} else if (result != -EFAULT) bad("prctl(PR_SET_NAME) while the page goes and comes", COMM, (u64)name, result, 0);
		result = mount_type(s);
		if (result != -ENOENT && result != -EFAULT) bad("mount(2)'s type while the page goes and comes", 100, (u64)s, result, -ENOENT);
	}
	join();
	sys(SYS_prctl, PR_SET_NAME, (u64)"uaccesstest", 0, 0, 0, 0);
	check(!wrong, "strings on a page that another thread takes away and gives back: ");
	put_number(rounds); put(" rounds, "); put_number(copied); put(" copied whole and "); put_number(faulted); put(" faulted (the page went ");
	put_number((s64)races); put(" times)");
	end();
	release(r);
}

static void race_terminator(int rounds, u64 nul_at, u64 len)
{
	// A string of @len bytes whose byte @nul_at the other thread makes NUL and 'x' again and again: the target is the
	// string up to that byte or the whole of it, as it was at some time, never a part of a word read twice
	struct region r = region(3);
	u8 *s = r.base + 2 * PAGE - 20;
	int shorter = 0, whole = 0;
	wrong = 0;
	write_string(r, s, len, 3, 1);
	s[nul_at] = 'x';
	races = 0;
	thread(flip, s + nul_at);
	for (int i = 0; i < rounds; i++) {
		s64 got = -1, result = symlink_with(s, link_path, &got);
		int ok = result == 0 && is_pattern(back, nul_at, 3) && (got == (s64)nul_at || (got == (s64)len && back[nul_at] == 'x'));
		for (u64 j = nul_at + 1; ok && got == (s64)len && j < len; j++) ok = back[j] == pattern(j, 3);
		if (!ok) bad("symlinkat while a byte becomes NUL and not", (s64)len, (u64)s, result == 0 ? got : result, (s64)len);
		else if (got == (s64)nul_at) shorter++;
		else whole++;
		result = mount_type(s);
		if (result != -ENOENT) bad("mount(2)'s type while a byte becomes NUL and not", (s64)len, (u64)s, result, -ENOENT);
	}
	join();
	check(!wrong, "a string whose byte "); put_number((s64)nul_at); put(" of "); put_number((s64)len);
	put(" another thread makes NUL and not again: "); put_number(rounds); put(" rounds, ");
	put_number(shorter); put(" up to it and "); put_number(whole); put(" whole (it changed ");
	put_number((s64)races); put(" times)");
	end();
	release(r);
}

// ---- a fork: the pages of each process are its own once it writes them ----

static void fork_copies(void)
{
	static const char child_link[] = "/tmp/uaccesstest-link-child";
	struct region r = region(3);
	u8 *s = r.base + 2 * PAGE - 50;
	int ok = 1;
	for (int round = 0; round < 20 && ok; round++) {
		write_string(r, s, 100, 11, 1);
		flush();
		s64 pid = sys(SYS_clone, SIGCHLD, 0, 0, 0, 0, 0);
		if (pid == 0) {
			s64 got = -1;
			for (u64 i = 0; i < 100; i++) s[i] = pattern(i, 12);
			s64 result = symlink_with(s, child_link, &got);
			sys(SYS_exit_group, result == 0 && got == 100 && is_pattern(back, 100, 12) ? 0 : 1, 0, 0, 0, 0, 0);
		}
		s64 got = -1;
		for (u64 i = 0; i < 100; i++) s[i] = pattern(i, 13);
		s64 result = symlink_with(s, link_path, &got);
		int status = 0;
		sys(SYS_wait4, (u64)pid, (u64)&status, 0, 0, 0, 0);
		ok = result == 0 && got == 100 && is_pattern(back, 100, 13) && status == 0;
	}
	sys(SYS_unlinkat, (u64)AT_FDCWD, (u64)child_link, 0, 0, 0, 0);
	check(ok, "each process's own string after a fork, 20 times"); end();
	release(r);
}

static int main(int argc, char **argv, char **envp)
{
	if (argc >= 3 && same(argv[1], child_word))
		return child_check(argc, argv, envp);
	const char *a = argc > 1 ? argv[1] : "2000";
	int rounds = (int)parse(&a);
	struct region r = region(3);

	symlink_targets(r);
	paths(r);
	task_names(r);
	mount_types(r);
	exec_strings();
	exec_faults();
	race_protection(rounds);
	race_terminator(rounds, 20, 40);
	race_terminator(rounds, 23, 30);
	fork_copies();
	sys(SYS_unlinkat, (u64)AT_FDCWD, (u64)link_path, 0, 0, 0, 0);
	release(r);

	put(failed ? "uaccesstest: FAILED\n" : "uaccesstest: passed\n");
	flush();
	return failed;
}

// The entry: the stack has argc, argv, the environment and the auxiliary vector
__attribute__((used)) static void start(u64 *stack)
{
	int argc = (int)stack[0];
	char **argv = (char **)(stack + 1);
	char **envp = argv + argc + 1;
	sys(SYS_exit_group, (u64)main(argc, argv, envp), 0, 0, 0, 0, 0);
	for (;;) { }
}

__asm__(".text\n.global _start\n.type _start, %function\n_start:\n\tmov x29, #0\n\tmov x30, #0\n\tmov x0, sp\n\tand sp, x0, #-16\n\tb start\n");

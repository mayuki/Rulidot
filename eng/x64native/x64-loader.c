// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
/*
 * x64-loader: an x86-64 program in the guest, whose kernel's ABI is arm64's (docs/x64-native.md). An arm64 program,
 * freestanding, that maps the x86-64 executable (and its interpreter, ld-linux-x86-64.so.2, if it has one) where
 * x86-64's addresses are (below 2^47), makes the x86-64 stack (argv, envp, auxv) and then says, by UDF #0x8664, that
 * its task is one of x86-64 from here: the kernel's CPU runs the rest as x86-64 code, unchanged, with x0 the entry
 * and x1 the stack (kernel/cpu/X64Machine.cs).
 *
 * The kernel gives a process addresses up to 2^48, and its mmap goes down from the top: everything from 2^47 up that
 * the loader does not have itself is made a mapping of no access, so that what the program maps comes below 2^47.
 * So is the part of the addresses that the CPU's process for the program has for itself (STUB_BASE).
 *
 *   x64-loader <program> [arguments...]
 *   binfmt_misc, with the flags P (and F): :x86-64:M::\x7fELF\x02\x01\x01\x00\x00\x00\x00\x00\x00\x00\x00\x00\x02\x00\x3e\x00:\xff\xff\xff\xff\xff\xfe\xfe\x00\xff\xff\xff\xff\xff\xff\xff\xff\xfe\xff\xff\xff:/x64-loader:PF
 *
 * clang --target=aarch64-linux-gnu -O2 -ffreestanding -nostdlib -static -fno-stack-protector \
 *     -fuse-ld=lld -Wl,--image-base=0xa00000000000 -o x64-loader x64-loader.c
 */
typedef unsigned char u8;
typedef unsigned short u16;
typedef unsigned int u32;
typedef int s32;
typedef unsigned long u64;
typedef long s64;

#define STUB_BASE 0x7E0000000000UL
#define STUB_SIZE 0x1000000UL
#define X64_END 0x7FFFFFFFF000UL /* x86-64's user addresses: up to a page below 2^47 */
#define TASK_END (1UL << 48)
#define PIE_BASE 0x555555554000UL
#define STACK_SIZE (8UL << 20)

#define SYS_openat 56
#define SYS_close 57
#define SYS_read 63
#define SYS_write 64
#define SYS_pread64 67
#define SYS_exit_group 94
#define SYS_rt_sigaction 134
#define SYS_prctl 167
#define SYS_getuid 174
#define SYS_geteuid 175
#define SYS_getgid 176
#define SYS_getegid 177
#define SYS_munmap 215
#define SYS_mmap 222
#define SYS_mprotect 226
#define SYS_getrandom 278

#define AT_FDCWD -100
#define PROT_READ 1
#define PROT_WRITE 2
#define PROT_EXEC 4
#define MAP_PRIVATE 2
#define MAP_FIXED 0x10
#define MAP_ANONYMOUS 0x20
#define MAP_NORESERVE 0x4000
#define MAP_FIXED_NOREPLACE 0x100000
#define MAP_POPULATE 0x8000

static inline s64 sys6(s64 n, s64 a, s64 b, s64 c, s64 d, s64 e, s64 f)
{
	register s64 x8 __asm__("x8") = n;
	register s64 x0 __asm__("x0") = a;
	register s64 x1 __asm__("x1") = b;
	register s64 x2 __asm__("x2") = c;
	register s64 x3 __asm__("x3") = d;
	register s64 x4 __asm__("x4") = e;
	register s64 x5 __asm__("x5") = f;
	__asm__ volatile("svc #0" : "+r"(x0) : "r"(x8), "r"(x1), "r"(x2), "r"(x3), "r"(x4), "r"(x5) : "memory");
	return x0;
}
#define sys(n, a, b, c) sys6(n, (s64)(a), (s64)(b), (s64)(c), 0, 0, 0)

static u64 str_len(const char *s) { u64 n = 0; while (s[n]) n++; return n; }
static int str_eq(const char *a, const char *b) { while (*a && *a == *b) a++, b++; return *a == *b; }
static void copy(void *to, const void *from, u64 n) { u8 *t = to; const u8 *f = from; while (n--) *t++ = *f++; }
static void zero(void *to, u64 n) { u8 *t = to; while (n--) *t++ = 0; }

void *memcpy(void *to, const void *from, u64 n) { copy(to, from, n); return to; }
void *memset(void *to, int c, u64 n) { u8 *t = to; while (n--) *t++ = (u8)c; return to; }

static void say(const char *s) { sys(SYS_write, 2, s, str_len(s)); }

static void say_number(s64 v)
{
	char b[24];
	int i = 23;
	int negative = v < 0;
	u64 u = negative ? (u64)-v : (u64)v;
	b[i] = 0;
	do b[--i] = (char)('0' + u % 10); while ((u /= 10) && i > 1);
	if (negative) b[--i] = '-';
	say(b + i);
}

static __attribute__((noreturn)) void fail(const char *what, s64 error)
{
	say("x64-loader: ");
	say(what);
	if (error) { say(": "); say_number(error); }
	say("\n");
	sys(SYS_exit_group, 127, 0, 0);
	__builtin_unreachable();
}

/* ELF */
struct ehdr { u8 ident[16]; u16 type, machine; u32 version; u64 entry, phoff, shoff; u32 flags; u16 ehsize, phentsize, phnum, shentsize, shnum, shstrndx; };
struct phdr { u32 type, flags; u64 offset, vaddr, paddr, filesz, memsz, align; };
#define PT_LOAD 1
#define PT_INTERP 3
#define PT_PHDR 6
#define ET_EXEC 2
#define ET_DYN 3

struct image { u64 base, entry, phdr, phnum, end; };

static u64 page_down(u64 v) { return v & ~4095UL; }
static u64 page_up(u64 v) { return (v + 4095) & ~4095UL; }

static struct phdr phdrs[64];

/* Maps an x86-64 ELF from fd; for one that is not ET_EXEC, near the hint (0: where the kernel likes). */
static void map_image(int fd, u64 hint, struct image *im, char *interp, u64 interp_size)
{
	struct ehdr e;
	if (sys6(SYS_pread64, fd, (s64)&e, sizeof e, 0, 0, 0) != sizeof e) fail("not an ELF file", 0);
	if (e.ident[0] != 0x7f || e.ident[1] != 'E' || e.ident[2] != 'L' || e.ident[3] != 'F' || e.ident[4] != 2 || e.machine != 0x3e)
		fail("not an x86-64 ELF executable", 0);
	if (e.phnum > 64 || e.phentsize != sizeof(struct phdr)) fail("too many program headers", e.phnum);
	if (sys6(SYS_pread64, fd, (s64)phdrs, e.phnum * sizeof(struct phdr), (s64)e.phoff, 0, 0) != (s64)(e.phnum * sizeof(struct phdr)))
		fail("no program headers", 0);
	u64 low = ~0UL, high = 0;
	for (int i = 0; i < e.phnum; i++) {
		struct phdr *p = &phdrs[i];
		if (p->type == PT_LOAD) {
			if (page_down(p->vaddr) < low) low = page_down(p->vaddr);
			if (page_up(p->vaddr + p->memsz) > high) high = page_up(p->vaddr + p->memsz);
		} else if (p->type == PT_INTERP && interp) {
			if (p->filesz >= interp_size) fail("the interpreter's name is too long", 0);
			sys6(SYS_pread64, fd, (s64)interp, (s64)p->filesz, (s64)p->offset, 0, 0);
			interp[p->filesz] = 0;
		}
	}
	if (low >= high) fail("nothing to load", 0);
	u64 span = high - low, bias;
	if (e.type == ET_EXEC) {
		s64 r = sys6(SYS_mmap, (s64)low, (s64)span, 0, MAP_PRIVATE | MAP_ANONYMOUS | MAP_NORESERVE | MAP_FIXED_NOREPLACE, -1, 0);
		if (r != (s64)low) fail("the program's addresses are taken", r);
		bias = 0;
	} else {
		s64 r = sys6(SYS_mmap, (s64)hint, (s64)span, 0, MAP_PRIVATE | MAP_ANONYMOUS | MAP_NORESERVE | (hint ? MAP_FIXED_NOREPLACE : 0), -1, 0);
		if (r < 0 && r > -4096 && hint) r = sys6(SYS_mmap, 0, (s64)span, 0, MAP_PRIVATE | MAP_ANONYMOUS | MAP_NORESERVE, -1, 0);
		if (r < 0 && r > -4096) fail("no room for the program", r);
		bias = (u64)r - low;
	}
	if (bias + high > X64_END) fail("the program is above x86-64's addresses", 0);
	im->phdr = 0;
	for (int i = 0; i < e.phnum; i++) {
		struct phdr *p = &phdrs[i];
		if (p->type == PT_PHDR) im->phdr = bias + p->vaddr;
		if (p->type != PT_LOAD) continue;
		int prot = (p->flags & 4 ? PROT_READ : 0) | (p->flags & 2 ? PROT_WRITE : 0) | (p->flags & 1 ? PROT_EXEC : 0);
		u64 start = page_down(bias + p->vaddr), file_end = bias + p->vaddr + p->filesz, end = page_up(bias + p->vaddr + p->memsz);
		if (!im->phdr && e.phoff >= p->offset && e.phoff < p->offset + p->filesz) im->phdr = bias + p->vaddr + (e.phoff - p->offset);
		if (p->filesz) {
			/* (a segment that is only read is mapped whole at once: each page that the program would fault on is a
			   trip through the kernel's CPU for x86-64 code, and through the kernel) */
			int populate = (prot & PROT_WRITE) || p->memsz > p->filesz ? 0 : MAP_POPULATE;
			s64 r = sys6(SYS_mmap, (s64)start, (s64)(page_up(file_end) - start), populate ? prot : prot | PROT_WRITE, MAP_PRIVATE | MAP_FIXED | populate, fd, (s64)page_down(p->offset));
			if (r != (s64)start) fail("a segment could not be mapped", r);
			/* (the rest of the last page of the file's part is the start of the zeroed part) */
			if (p->memsz > p->filesz) zero((void *)file_end, page_up(file_end) - file_end);
			if (!populate && !(prot & PROT_WRITE)) sys(SYS_mprotect, start, page_up(file_end) - start, prot);
		}
		u64 zero_from = p->filesz ? page_up(file_end) : start;
		if (end > zero_from) {
			s64 r = sys6(SYS_mmap, (s64)zero_from, (s64)(end - zero_from), prot, MAP_PRIVATE | MAP_ANONYMOUS | MAP_FIXED, -1, 0);
			if (r != (s64)zero_from) fail("a segment's zeroes could not be mapped", r);
		}
	}
	im->base = bias;
	im->entry = bias + e.entry;
	im->phnum = e.phnum;
	im->end = bias + high;
}

/* Everything of [2^47, 2^48) that is free, and the stub's range, made mappings of no access */
static char maps[65536];

static u64 hex(const char **s)
{
	u64 v = 0;
	for (;; (*s)++) {
		char c = **s;
		if (c >= '0' && c <= '9') v = v * 16 + (u64)(c - '0');
		else if (c >= 'a' && c <= 'f') v = v * 16 + (u64)(c - 'a' + 10);
		else return v;
	}
}

static void reserve(u64 from, u64 to)
{
	if (to <= from) return;
	sys6(SYS_mmap, (s64)from, (s64)(to - from), 0, MAP_PRIVATE | MAP_ANONYMOUS | MAP_NORESERVE | MAP_FIXED_NOREPLACE, -1, 0);
}

/* Without /proc (a chroot): what is free of a range, found by halves around what is mapped */
static void reserve_halves(u64 from, u64 to)
{
	if (to <= from) return;
	s64 r = sys6(SYS_mmap, (s64)from, (s64)(to - from), 0, MAP_PRIVATE | MAP_ANONYMOUS | MAP_NORESERVE | MAP_FIXED_NOREPLACE, -1, 0);
	if (r == (s64)from || to - from <= 4096) return;
	if (r >= 0 || r < -4095) sys(SYS_munmap, r, to - from, 0); /* (a kernel that took it for a hint) */
	u64 mid = page_down(from + (to - from) / 2);
	if (mid == from) mid = from + 4096;
	reserve_halves(from, mid);
	reserve_halves(mid, to);
}

static void keep_above(void)
{
	s64 r = sys6(SYS_mmap, STUB_BASE, STUB_SIZE, 0, MAP_PRIVATE | MAP_ANONYMOUS | MAP_NORESERVE | MAP_FIXED_NOREPLACE, -1, 0);
	if (r != (s64)STUB_BASE) fail("the addresses of the CPU's process are taken", r);
	int fd = (int)sys6(SYS_openat, AT_FDCWD, (s64)"/proc/self/maps", 0, 0, 0, 0);
	if (fd < 0) {
		reserve_halves(X64_END, TASK_END);
		return;
	}
	u64 n = 0;
	for (;;) {
		s64 got = sys(SYS_read, fd, maps + n, sizeof maps - 1 - n);
		if (got <= 0) break;
		n += (u64)got;
	}
	sys(SYS_close, fd, 0, 0);
	maps[n] = 0;
	u64 free_from = X64_END;
	for (const char *s = maps; *s;) {
		u64 start = hex(&s);
		s++;
		u64 end = hex(&s);
		while (*s && *s != '\n') s++;
		if (*s) s++;
		if (end <= X64_END) continue;
		if (start < X64_END) start = X64_END;
		reserve(free_from, start);
		free_from = end;
	}
	reserve(free_from, TASK_END);
}

/* What is said if the CPU cannot run x86-64 code: UDF is then an undefined instruction */
static void no_x64(int sig)
{
	(void)sig;
	say("x64-loader: this machine's CPU does not run x86-64 code (on Linux on x64, with RULIDOT_X64_NATIVE=1)\n");
	sys(SYS_exit_group, 126, 0, 0);
}

#define AT_NULL 0
#define AT_PHDR 3
#define AT_PHENT 4
#define AT_PHNUM 5
#define AT_PAGESZ 6
#define AT_BASE 7
#define AT_FLAGS 8
#define AT_ENTRY 9
#define AT_UID 11
#define AT_EUID 12
#define AT_GID 13
#define AT_EGID 14
#define AT_PLATFORM 15
#define AT_HWCAP 16
#define AT_CLKTCK 17
#define AT_SECURE 23
#define AT_RANDOM 25
#define AT_HWCAP2 26
#define AT_EXECFN 31
#define AT_MINSIGSTKSZ 51

#define PR_SET_MM 35
#define PR_SET_MM_START_CODE 1
#define PR_SET_MM_END_CODE 2
#define PR_SET_MM_START_DATA 3
#define PR_SET_MM_END_DATA 4
#define PR_SET_MM_START_STACK 5
#define PR_SET_MM_START_BRK 6
#define PR_SET_MM_BRK 7
#define PR_SET_MM_ARG_START 8
#define PR_SET_MM_ARG_END 9
#define PR_SET_MM_ENV_START 10
#define PR_SET_MM_ENV_END 11

static char interp_name[256];

__attribute__((used, noreturn)) void loader_main(s64 *sp)
{
	s64 argc = sp[0];
	char **argv = (char **)(sp + 1), **envp = argv + argc + 1;
	s64 envc = 0;
	while (envp[envc]) envc++;
	u64 *aux = (u64 *)(envp + envc + 1);
	const char *execfn = 0;
	u64 secure = 0;
	for (u64 *a = aux; a[0]; a += 2) {
		if (a[0] == AT_EXECFN) execfn = (const char *)a[1];
		if (a[0] == AT_SECURE) secure = a[1];
	}
	if (argc < 2) fail("usage: x64-loader <program> [arguments...]", 0);
	/* binfmt_misc with P: the program's path, then its own argv[0]; by hand: the path is argv[0] too */
	const char *path = argv[1];
	char **args = argv + 2;
	s64 nargs = argc - 2;
	int by_binfmt = execfn && str_eq(execfn, path) && argc >= 3;
	if (!by_binfmt) { args = argv + 1; nargs = argc - 1; }

	struct { void *handler; u64 flags; void *restorer; u64 mask; } sa = { (void *)no_x64, 0, 0, 0 };
	sys6(SYS_rt_sigaction, 4 /* SIGILL */, (s64)&sa, 0, 8, 0, 0);

	keep_above();

	int fd = (int)sys6(SYS_openat, AT_FDCWD, (s64)path, 0 /* O_RDONLY */, 0, 0, 0);
	if (fd < 0) { say(path); say(": "); fail("cannot open", fd); }
	struct image program = { 0 }, interp = { 0 };
	map_image(fd, PIE_BASE, &program, interp_name, sizeof interp_name);
	u64 entry = program.entry;
	if (interp_name[0]) {
		int ifd = (int)sys6(SYS_openat, AT_FDCWD, (s64)interp_name, 0, 0, 0, 0);
		if (ifd < 0) { say(interp_name); say(": "); fail("cannot open the interpreter", ifd); }
		map_image(ifd, 0, &interp, 0, 0);
		sys(SYS_close, ifd, 0, 0);
		entry = interp.entry;
	}
	sys(SYS_close, fd, 0, 0);

	/* The break after the program, where x86-64 can reach it (as root: the kernel's own is after the loader) */
	u64 brk = page_up(program.end);
	sys6(SYS_prctl, PR_SET_MM, PR_SET_MM_START_DATA, (s64)program.base, 0, 0, 0);
	sys6(SYS_prctl, PR_SET_MM, PR_SET_MM_END_DATA, (s64)program.end, 0, 0, 0);
	sys6(SYS_prctl, PR_SET_MM, PR_SET_MM_START_BRK, (s64)brk, 0, 0, 0);
	sys6(SYS_prctl, PR_SET_MM, PR_SET_MM_BRK, (s64)brk, 0, 0, 0);

	/* The stack */
	s64 r = sys6(SYS_mmap, 0, STACK_SIZE, PROT_READ | PROT_WRITE, MAP_PRIVATE | MAP_ANONYMOUS | MAP_NORESERVE, -1, 0);
	if (r < 0 && r > -4096) fail("no stack", r);
	u64 top = (u64)r + STACK_SIZE;
	if (top > X64_END) fail("the stack is above x86-64's addresses", 0);
	char *s = (char *)top;
	/* strings: the program's path, the platform, random bytes, the environment and the arguments */
	u64 l = str_len(path) + 1;
	s -= l; copy(s, path, l); char *x_execfn = s;
	s -= 7; copy(s, "x86_64", 7); char *x_platform = s;
	s -= 16; char *x_random = s;
	if (sys(SYS_getrandom, x_random, 16, 0) != 16) zero(x_random, 16);
	char *x_env_end = s, *x_env_start;
	char **x_env = (char **)0;
	(void)x_env;
	/* (copied in order, the environment above the arguments, as the kernel lays them out) */
	u64 env_bytes = 0, arg_bytes = 0;
	for (s64 i = 0; i < envc; i++) env_bytes += str_len(envp[i]) + 1;
	for (s64 i = 0; i < nargs; i++) arg_bytes += str_len(args[i]) + 1;
	s -= env_bytes;
	x_env_start = s;
	char *arg_strings = s - arg_bytes;
	s = arg_strings;
	u64 nptr = 1 + (u64)nargs + 1 + (u64)envc + 1 + 2 * 20;
	u64 *p = (u64 *)(((u64)s - nptr * 8) & ~15UL);
	u64 *q = p;
	*q++ = (u64)nargs;
	char *w = arg_strings;
	for (s64 i = 0; i < nargs; i++) { u64 n = str_len(args[i]) + 1; copy(w, args[i], n); *q++ = (u64)w; w += n; }
	*q++ = 0;
	w = x_env_start;
	for (s64 i = 0; i < envc; i++) { u64 n = str_len(envp[i]) + 1; copy(w, envp[i], n); *q++ = (u64)w; w += n; }
	*q++ = 0;
#define AUX(k, v) do { *q++ = (k); *q++ = (u64)(v); } while (0)
	AUX(AT_PHDR, program.phdr);
	AUX(AT_PHENT, sizeof(struct phdr));
	AUX(AT_PHNUM, program.phnum);
	AUX(AT_PAGESZ, 4096);
	AUX(AT_BASE, interp.base);
	AUX(AT_FLAGS, 0);
	AUX(AT_ENTRY, program.entry);
	AUX(AT_UID, sys(SYS_getuid, 0, 0, 0));
	AUX(AT_EUID, sys(SYS_geteuid, 0, 0, 0));
	AUX(AT_GID, sys(SYS_getgid, 0, 0, 0));
	AUX(AT_EGID, sys(SYS_getegid, 0, 0, 0));
	AUX(AT_SECURE, secure);
	AUX(AT_RANDOM, x_random);
	AUX(AT_HWCAP, 0x178bfbffUL);
	AUX(AT_HWCAP2, 0);
	AUX(AT_CLKTCK, 100);
	AUX(AT_PLATFORM, x_platform);
	AUX(AT_EXECFN, x_execfn);
	/* (a signal's frames: the kernel's arm64 one, and the x86-64 one below it) */
	AUX(AT_MINSIGSTKSZ, 10240);
	AUX(AT_NULL, 0);
	(void)x_env_end;

	/* /proc/self/cmdline and environ: the program's */
	sys6(SYS_prctl, PR_SET_MM, PR_SET_MM_ARG_START, (s64)arg_strings, 0, 0, 0);
	sys6(SYS_prctl, PR_SET_MM, PR_SET_MM_ARG_END, (s64)(arg_strings + arg_bytes), 0, 0, 0);
	sys6(SYS_prctl, PR_SET_MM, PR_SET_MM_ENV_START, (s64)x_env_start, 0, 0, 0);
	sys6(SYS_prctl, PR_SET_MM, PR_SET_MM_ENV_END, (s64)(x_env_start + env_bytes), 0, 0, 0);

	register u64 x0 __asm__("x0") = entry;
	register u64 x1 __asm__("x1") = (u64)p;
	__asm__ volatile("udf #0x8664" :: "r"(x0), "r"(x1));
	fail("the CPU went on after the switch", 0);
}

__attribute__((naked, used)) void _start(void)
{
	__asm__ volatile(
		"mov x0, sp\n"
		"and sp, x0, #~15\n"
		"bl loader_main\n"
		"udf #0\n");
}

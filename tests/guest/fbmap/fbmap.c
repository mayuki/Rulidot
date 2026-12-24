// SPDX-License-Identifier: MIT
// The guest's framebuffer through a mapping, checked in the guest (tests/Rulidot.Test, FramebufferTests): fbmap maps
// /dev/fb0, draws through the mappings and checks what the rulidot-fb driver refuses: a mapping past the buffer's
// pages, and another size while a mapping lasts. It stops at /tmp/fb-a and at /tmp/fb-b until the test makes them,
// so that the test reads the picture on the host in between.
//
// It uses no C library and is built by a compiler alone (eng/build-guest-fbmap.sh; static, AArch64). The exit
// status is the number of the check that failed, or 0.

typedef unsigned int u32;
typedef unsigned long u64;

static long call(long number, long a, long b, long c, long d, long e, long f)
{
	register long x8 __asm__("x8") = number;
	register long x0 __asm__("x0") = a;
	register long x1 __asm__("x1") = b;
	register long x2 __asm__("x2") = c;
	register long x3 __asm__("x3") = d;
	register long x4 __asm__("x4") = e;
	register long x5 __asm__("x5") = f;

	__asm__ volatile("svc #0" : "+r"(x0) : "r"(x8), "r"(x1), "r"(x2), "r"(x3), "r"(x4), "r"(x5) : "memory");
	return x0;
}

enum { IOCTL = 29, FACCESSAT = 48, OPENAT = 56, CLOSE = 57, PREAD64 = 67, EXIT_GROUP = 94, NANOSLEEP = 101,
       MUNMAP = 215, MMAP = 222 };
enum { GET_VAR = 0x4600, PUT_VAR = 0x4601, GET_FIX = 0x4602, EBUSY = 16, EINVAL = 22, PAGE = 4096 };

static long map(int fd, u64 length, u64 offset)
{
	return call(MMAP, 0, length, 3 /* PROT_READ | PROT_WRITE */, 1 /* MAP_SHARED */, fd, offset);
}

static void wait_for(const char *path)
{
	static const u64 ten_ms[2] = { 0, 10000000 };

	while (call(FACCESSAT, -100, (long)path, 0, 0, 0, 0))
		call(NANOSLEEP, (long)ten_ms, 0, 0, 0, 0, 0);
}

#define CHECK(n, condition) do { if (!(condition)) call(EXIT_GROUP, n, 0, 0, 0, 0, 0); } while (0)

void run(void)
{
	u32 var[40], next[40], fix[20], pixel = 0; /* fb_var_screeninfo, fb_fix_screeninfo */
	int fd = call(OPENAT, -100, (long)"/dev/fb0", 2 /* O_RDWR */, 0, 0, 0);
	u64 length, pages;
	volatile u32 *p, *last;

	CHECK(1, fd >= 0);
	CHECK(2, !call(IOCTL, fd, GET_VAR, (long)var, 0, 0, 0));
	CHECK(3, !call(IOCTL, fd, GET_FIX, (long)fix, 0, 0, 0));
	length = (u64)fix[12] * var[1]; /* line_length * yres */
	pages = (length + PAGE - 1) / PAGE;
	CHECK(4, fix[6] == length && fix[12] == var[0] * 4); /* smem_len */

	/* No mapping reaches past the buffer's pages. */
	CHECK(5, map(fd, (pages + 1) * PAGE, 0) == -EINVAL);
	CHECK(6, map(fd, PAGE, pages * PAGE) == -EINVAL);
	CHECK(7, map(fd, 2 * PAGE, (pages - 1) * PAGE) == -EINVAL);
	p = (volatile u32 *)map(fd, length, 0);
	CHECK(8, (u64)p < -4095UL);
	last = (volatile u32 *)map(fd, PAGE, (pages - 1) * PAGE);
	CHECK(9, (u64)last < -4095UL);

	/* The mappings and read(2) are the same memory. */
	p[0] = 0x00112233;
	p[var[0]] = 0x04030201;
	last[0] = 0x00abcdef;
	CHECK(10, call(PREAD64, fd, (long)&pixel, 4, (pages - 1) * PAGE, 0, 0) == 4 && pixel == 0x00abcdef);
	CHECK(11, p[(pages - 1) * PAGE / 4] == 0x00abcdef);

	/* Another size needs another buffer, which a mapping forbids. The current mode is accepted. */
	for (int i = 0; i < 40; i++)
		next[i] = var[i];
	next[0] = next[2] = 400;
	next[1] = next[3] = 300;
	CHECK(12, call(IOCTL, fd, PUT_VAR, (long)next, 0, 0, 0) == -EBUSY);
	CHECK(13, !call(IOCTL, fd, PUT_VAR, (long)var, 0, 0, 0));
	CHECK(14, p[0] == 0x00112233);
	p[1] = 0x00aa55aa; /* the test reads the picture */
	wait_for("/tmp/fb-a");

	/* Without the mappings the program sets its size. The new mapping outlives the descriptor. */
	CHECK(15, !call(MUNMAP, (long)p, length, 0, 0, 0, 0));
	CHECK(16, call(IOCTL, fd, PUT_VAR, (long)next, 0, 0, 0) == -EBUSY);
	CHECK(17, !call(MUNMAP, (long)last, PAGE, 0, 0, 0, 0));
	CHECK(18, !call(IOCTL, fd, PUT_VAR, (long)next, 0, 0, 0));
	CHECK(19, !call(IOCTL, fd, GET_VAR, (long)var, 0, 0, 0) && var[0] == 400 && var[1] == 300 && var[6] == 32);
	CHECK(20, !call(IOCTL, fd, GET_FIX, (long)fix, 0, 0, 0) && fix[12] == 1600 && fix[6] == 480000);
	p = (volatile u32 *)map(fd, 480000, 0);
	CHECK(21, (u64)p < -4095UL);
	CHECK(22, p[0] == 0); /* a new buffer is zero */
	CHECK(23, !call(CLOSE, fd, 0, 0, 0, 0, 0));
	p[400 * 300 - 1] = 0x00445566;
	p[0] = 0x00aa55aa;
	wait_for("/tmp/fb-b");
	call(EXIT_GROUP, 0, 0, 0, 0, 0, 0);
}

__asm__(".globl _start\n_start:\n\tmov x29, #0\n\tbl run\n");

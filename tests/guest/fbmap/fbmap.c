// SPDX-License-Identifier: MIT
// The guest's framebuffer through a mapping, checked in the guest (tests/Rulidot.Test, FramebufferTests): fbmap maps
// /dev/fb0, draws through the mappings and checks what the rulidot-fb driver refuses: a mapping past the buffer's
// pages, and another size while a mapping lasts or while a read() or a write() of the pixels is under way. It stops
// at /tmp/fb-a and at /tmp/fb-b until the test makes them, so that the test reads the picture on the host in between.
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

enum { IOCTL = 29, FACCESSAT = 48, OPENAT = 56, CLOSE = 57, READ = 63, PREAD64 = 67, PWRITE64 = 68, EXIT_GROUP = 94,
       NANOSLEEP = 101, KILL = 129, MUNMAP = 215, CLONE = 220, MMAP = 222, WAIT4 = 260, USERFAULTFD = 282 };
enum { GET_VAR = 0x4600, PUT_VAR = 0x4601, GET_FIX = 0x4602, EBUSY = 16, EINVAL = 22, PAGE = 4096 };
#define UFFDIO_API 0xc018aa3fUL
#define UFFDIO_REGISTER 0xc020aa00UL
#define UFFDIO_COPY 0xc028aa03UL

static long map(int fd, u64 length, u64 offset)
{
	return call(MMAP, 0, length, 3 /* PROT_READ | PROT_WRITE */, 1 /* MAP_SHARED */, fd, offset);
}

static const u64 ten_ms[2] = { 0, 10000000 };

static void wait_for(const char *path)
{
	while (call(FACCESSAT, -100, (long)path, 0, 0, 0, 0))
		call(NANOSLEEP, (long)ten_ms, 0, 0, 0, 0, 0);
}

#define CHECK(n, condition) do { if (!(condition)) call(EXIT_GROUP, n, 0, 0, 0, 0, 0); } while (0)

/*
 * A mode change while a write() or a read() of the pixels sleeps in the fault of its user page must be refused: it
 * would free the buffer under the copy. The page is a userfaultfd page. A child process, which has the same open
 * file, takes the fault's message, tries the mode change and only then supplies the page; its exit status is 0 when
 * the change was refused as busy. Afterwards the copy is whole and the mode changes. (After unkernel's kwtest.)
 */
static void while_copying(int fd, const u32 *var)
{
	static char filler[PAGE];
	u64 api[3] = { 0xaa /* UFFD_API */, 0, 0 }, registration[4], message[4];
	u32 small[40], word = 0;
	int uffd = call(USERFAULTFD, 0, 0, 0, 0, 0, 0);
	char *area = (char *)call(MMAP, 0, 2 * PAGE, 3, 0x22 /* MAP_PRIVATE | MAP_ANONYMOUS */, -1, 0);

	CHECK(30, uffd >= 0 && (u64)area < -4095UL);
	registration[0] = (u64)area;
	registration[1] = 2 * PAGE;
	registration[2] = 1; /* UFFDIO_REGISTER_MODE_MISSING */
	registration[3] = 0;
	CHECK(31, !call(IOCTL, uffd, UFFDIO_API, (long)api, 0, 0, 0) && !call(IOCTL, uffd, UFFDIO_REGISTER, (long)registration, 0, 0, 0));
	for (int i = 0; i < PAGE; i++)
		filler[i] = 'w';
	for (int i = 0; i < 40; i++)
		small[i] = var[i];
	small[0] = small[1] = small[2] = small[3] = 128;

	for (int i = 0; i < 2; i++) { /* a write(), then a read() */
		char *page = area + i * PAGE;
		u32 attempt[40];
		int status = -1, tries = 0;
		long copied, child;

		for (int k = 0; k < 40; k++)
			attempt[k] = small[k];
		child = call(CLONE, 17 /* SIGCHLD */, 0, 0, 0, 0, 0);
		CHECK(32, child >= 0);
		if (!child) {
			u64 supply[5] = { (u64)page, (u64)filler, PAGE, 0, 0 };
			long during;

			if (call(READ, uffd, (long)message, sizeof(message), 0, 0, 0) != sizeof(message))
				call(EXIT_GROUP, 2, 0, 0, 0, 0, 0);
			during = call(IOCTL, fd, PUT_VAR, (long)attempt, 0, 0, 0);
			if (call(IOCTL, uffd, UFFDIO_COPY, (long)supply, 0, 0, 0))
				call(EXIT_GROUP, 3, 0, 0, 0, 0, 0);
			call(EXIT_GROUP, during == -EBUSY ? 0 : 1, 0, 0, 0, 0, 0);
		}
		copied = call(i ? PREAD64 : PWRITE64, fd, (long)page, PAGE, 0, 0, 0);
		while (!call(WAIT4, child, (long)&status, 1 /* WNOHANG */, 0, 0, 0) && ++tries < 500)
			call(NANOSLEEP, (long)ten_ms, 0, 0, 0, 0, 0);
		if (tries == 500)
			call(KILL, child, 9, 0, 0, 0, 0);
		CHECK(33, tries < 500);			/* the copy slept in its fault, and the child saw it */
		CHECK(34, status != 1 << 8);		/* the mode change was refused meanwhile */
		CHECK(35, !status);
		CHECK(36, copied == PAGE);
		/* The write() put the page's bytes into the pixels, and the read() the pixels (zero) over them. */
		CHECK(37, call(PREAD64, fd, (long)&word, 4, 0, 0, 0) == 4 && word == (i ? 0 : 0x77777777));
		CHECK(38, *(volatile u32 *)page == (i ? 0 : 0x77777777));
		CHECK(39, !call(IOCTL, fd, PUT_VAR, (long)attempt, 0, 0, 0));
		for (int k = 0; k < 40; k++)
			attempt[k] = var[k];
		CHECK(40, !call(IOCTL, fd, PUT_VAR, (long)attempt, 0, 0, 0));
	}
	CHECK(41, !call(MUNMAP, (long)area, 2 * PAGE, 0, 0, 0, 0) && !call(CLOSE, uffd, 0, 0, 0, 0, 0));
}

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
	while_copying(fd, var);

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

// now: the guest's monotonic clock in seconds, to the nanosecond (arm64, freestanding: BusyBox's date has no %N)
typedef long s64;
static s64 sys(s64 n, s64 a, s64 b, s64 c)
{
	register s64 x8 __asm__("x8") = n, x0 __asm__("x0") = a, x1 __asm__("x1") = b, x2 __asm__("x2") = c;
	__asm__ volatile("svc #0" : "+r"(x0) : "r"(x8), "r"(x1), "r"(x2) : "memory");
	return x0;
}
void _start(void)
{
	s64 ts[2];
	sys(113, 1, (s64)ts, 0);
	char b[32];
	int i = 31;
	b[i--] = '\n';
	s64 ns = ts[1];
	for (int k = 0; k < 9; k++) { b[i--] = (char)('0' + ns % 10); ns /= 10; }
	b[i--] = '.';
	s64 s = ts[0];
	do { b[i--] = (char)('0' + s % 10); s /= 10; } while (s);
	sys(64, 1, (s64)(b + i + 1), 31 - i);
	sys(94, 0, 0, 0);
}

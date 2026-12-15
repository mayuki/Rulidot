// The least program: exit(0), no libc.
void _start(void)
{
#if defined(__aarch64__)
    register long x8 __asm__("x8") = 93, x0 __asm__("x0") = 0;
    __asm__ volatile("svc 0" : : "r"(x8), "r"(x0));
#else
    __asm__ volatile("syscall" : : "a"(60L), "D"(0L));
#endif
    for (;;) ;
}

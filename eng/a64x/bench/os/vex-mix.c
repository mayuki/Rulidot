// What it costs on this CPU to run an instruction of the old SSE encoding while the upper halves of the vector
// registers are in use (an instruction of 256 bits or more has written one, and no VZEROUPPER since), a loop
// iteration each (ns): docs/process-start-performance.md, The upper halves of the vector registers. x64 only;
// the rows that name a ZMM register are left out where the CPU has no AVX-512.
#include <stdio.h>
#include <stdint.h>
#include <time.h>
static uint64_t now(void) { struct timespec t; clock_gettime(CLOCK_MONOTONIC, &t); return t.tv_sec * 1000000000ull + t.tv_nsec; }
static char buf[256] __attribute__((aligned(64)));
#define N 20000000
#define RUN(name, body) do { \
    __asm__ volatile("vzeroupper"); \
    uint64_t t0 = now(); \
    for (long i = 0; i < N; i++) { __asm__ volatile(body : : "r"(buf) : "xmm0", "xmm1", "xmm8", "memory"); } \
    uint64_t t1 = now(); \
    __asm__ volatile("vzeroupper"); \
    printf("%-64s %6.2f ns\n", name, (double)(t1 - t0) / N); } while (0)
// (a row is run where the CPU has the instructions it is made of: those with a ZMM register need AVX-512)
#define RUN512(name, body) do { if (avx512) RUN(name, body); else printf("%-64s (no AVX-512 on this CPU)\n", name); } while (0)
int main(void)
{
    __builtin_cpu_init();
    if (!__builtin_cpu_supports("avx")) { printf("this CPU has no AVX: nothing to measure\n"); return 0; }
    int avx512 = __builtin_cpu_supports("avx512f");
    RUN("legacy xorps, then VEX-128 vxorps (clean)", "xorps %%xmm0, %%xmm0\n movups %%xmm0, 64(%0)\n vxorps %%xmm1, %%xmm1, %%xmm1\n vmovdqu %%xmm1, 96(%0)");
    RUN("VEX-128 only", "vxorps %%xmm0, %%xmm0, %%xmm0\n vmovdqu %%xmm0, 64(%0)\n vxorps %%xmm1, %%xmm1, %%xmm1\n vmovdqu %%xmm1, 96(%0)");
    RUN512("store of zmm8 (zeroed by VEX-128), legacy, VEX-128", "vxorps %%xmm8, %%xmm8, %%xmm8\n vmovdqu32 %%zmm8, (%0)\n xorps %%xmm0, %%xmm0\n movups %%xmm0, 64(%0)\n vxorps %%xmm1, %%xmm1, %%xmm1\n vmovdqu %%xmm1, 96(%0)");
    RUN("store of ymm8 (zeroed by VEX-128), legacy, VEX-128", "vxorps %%xmm8, %%xmm8, %%xmm8\n vmovdqu %%ymm8, (%0)\n xorps %%xmm0, %%xmm0\n movups %%xmm0, 64(%0)\n vxorps %%xmm1, %%xmm1, %%xmm1\n vmovdqu %%xmm1, 96(%0)");
    RUN512("store of zmm8, vzeroupper, legacy, VEX-128", "vxorps %%xmm8, %%xmm8, %%xmm8\n vmovdqu32 %%zmm8, (%0)\n vzeroupper\n xorps %%xmm0, %%xmm0\n movups %%xmm0, 64(%0)\n vxorps %%xmm1, %%xmm1, %%xmm1\n vmovdqu %%xmm1, 96(%0)");
    RUN512("store of zmm8, VEX-128 only", "vxorps %%xmm8, %%xmm8, %%xmm8\n vmovdqu32 %%zmm8, (%0)\n vxorps %%xmm0, %%xmm0, %%xmm0\n vmovdqu %%xmm0, 64(%0)\n vxorps %%xmm1, %%xmm1, %%xmm1\n vmovdqu %%xmm1, 96(%0)");
    RUN("load into ymm8 (dirty), legacy, VEX-128", "vmovdqu (%0), %%ymm8\n xorps %%xmm0, %%xmm0\n movups %%xmm0, 64(%0)\n vxorps %%xmm1, %%xmm1, %%xmm1\n vmovdqu %%xmm1, 96(%0)");
    RUN("load into ymm8 (dirty), vzeroupper, legacy, VEX-128", "vmovdqu (%0), %%ymm8\n vzeroupper\n xorps %%xmm0, %%xmm0\n movups %%xmm0, 64(%0)\n vxorps %%xmm1, %%xmm1, %%xmm1\n vmovdqu %%xmm1, 96(%0)");
    RUN("load into ymm8 once dirty: legacy only", "xorps %%xmm0, %%xmm0\n movups %%xmm0, 64(%0)");
    RUN("vzeroupper alone", "vzeroupper");
    __asm__ volatile("stmxcsr 128(%0)" : : "r"(buf) : "memory");
    RUN("dirty ymm8, ldmxcsr, vzeroupper (the engine's entry as it is)", "vmovdqu (%0), %%ymm8\n ldmxcsr 128(%0)\n vzeroupper");
    RUN("dirty ymm8, vzeroupper, ldmxcsr", "vmovdqu (%0), %%ymm8\n vzeroupper\n ldmxcsr 128(%0)");
    RUN("dirty ymm8, vldmxcsr, vzeroupper", "vmovdqu (%0), %%ymm8\n vldmxcsr 128(%0)\n vzeroupper");
    RUN("dirty ymm8, stmxcsr, VEX-128", "vmovdqu (%0), %%ymm8\n stmxcsr 132(%0)\n vxorps %%xmm1, %%xmm1, %%xmm1");
    RUN("dirty ymm8, vzeroupper only", "vmovdqu (%0), %%ymm8\n vzeroupper");
    RUN512("dirty zmm8 (512-bit load), legacy, VEX-128", "vmovdqu32 (%0), %%zmm8\n xorps %%xmm0, %%xmm0\n movups %%xmm0, 64(%0)\n vxorps %%xmm1, %%xmm1, %%xmm1\n vmovdqu %%xmm1, 96(%0)");
    RUN("vxorps ymm0 (256-bit zeroing), legacy, VEX-128", "vxorps %%ymm0, %%ymm0, %%ymm0\n xorps %%xmm1, %%xmm1\n movups %%xmm1, 64(%0)\n vxorps %%xmm8, %%xmm8, %%xmm8\n vmovdqu %%xmm8, 96(%0)");
    RUN("vxorps ymm0, legacy only (no VEX after)", "vxorps %%ymm0, %%ymm0, %%ymm0\n xorps %%xmm1, %%xmm1\n movups %%xmm1, 64(%0)");
    RUN("vxorps ymm0, legacy scalar cvtsi2sd, VEX-128", "vxorps %%ymm0, %%ymm0, %%ymm0\n cvtsi2sd %%eax, %%xmm1\n vxorps %%xmm8, %%xmm8, %%xmm8");
    RUN("stmxcsr + ldmxcsr", "stmxcsr 128(%0)\n ldmxcsr 128(%0)\n");
    return 0;
}

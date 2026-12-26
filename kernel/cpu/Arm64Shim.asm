; SPDX-License-Identifier: GPL-2.0-or-later
; Copyright (C) 2026 Mayuki Sawatari
;
; What runs at EL1 in the virtual machine that the guest's own code runs in at EL0, on an arm64 host (Arm64Machine.cs,
; which says how the two sides work together; docs/guest-cpu-engine.md, "The guest's code unchanged on Windows on Arm").
; eng/gen-arm64-shim.ps1 assembles it into Arm64Shim.g.cs.
;
; TTBR1 maps all of guest-physical memory, at 0xFFFF_0000_0000_0000 plus its address, for EL1 alone: this code, the box
; below and the kernel's memory are reached there. TTBR0 is the guest's, with tables that this code fills from the
; kernel's own (the Sv48 layout of include/kw_emu.h) as the guest faults on its pages.
;
; TPIDR_EL1 holds the box's address, SP_EL1 its scratch's, and neither changes. Interrupts are masked at EL1 all the
; time: they are taken from EL0 alone.
;
; The hypervisor takes every access to the virtual timer and to its counter (CNTVCT_EL0): a third of a microsecond each,
; where a call without them is a tenth. So a call touches neither. The timer ticks on whatever the processor does, and a
; slice is a number of ticks that EL0 may see.

        AREA    |.text|, CODE, READONLY, ALIGN=12

; The box: a page that the host and this code share (Arm64Machine.cs, Box). A line of the caches that one side writes and
; the other reads goes from one core to another and back, a twentieth of a microsecond or more each time. So a call has
; all that it must say in the word at B_STATE, both ways; what the host asks for besides is written when it is other
; than before; and what one side alone needs is in lines of its own.
B_STATE         EQU 0x000   ; by the host S_GO, and from bit 8 what to flush: 1 everything, 2 B_FLUSH_PAGES operands of
                            ; TLBI VAE1 at B_FLUSH_LIST. By this code S_DONE, from bit 8 why (R_*), and from bit 16 how
                            ; many ticks EL0 has seen
B_HOST_SLEEPS   EQU 0x080   ; (32 bits, alone in its line) the host's thread sleeps until it is woken
; What the host asks for
B_REGS          EQU 0x100   ; struct kw_regs
B_TTBR0         EQU 0x108   ; the guest's tables and ASID
B_FLUSH_PAGES   EQU 0x118
B_SLICE         EQU 0x120   ; how many ticks of the timer EL0 may see
B_TICK          EQU 0x128   ; a tick, by CNTVCT_EL0
B_IRQ_WORD      EQU 0x130   ; the word of pending interrupts, which is looked at at every tick; 0: none
B_KTABLE        EQU 0x138   ; the kernel's root table for the guest's addresses
B_KPHYS         EQU 0x140   ; physical address 0 of the kernel's page table entries,
B_KLIMIT        EQU 0x148   ; how many bytes there are from there on,
B_KDESC         EQU 0x150   ; and the descriptor of its first page, without permissions
B_LAST          EQU 0x160   ; where the pages for tables end
B_POPULATED     EQU 0x168   ; a byte for each 64 KiB of physical memory: whether stage 2 has been given it
B_PARK          EQU 0x170   ; after how many looks without a call the processor leaves the machine
; What this code says of a stop that is not a system call
B_ESR           EQU 0x180
B_FAR           EQU 0x188
; This code's own
B_REASON        EQU 0x200
B_SEEN          EQU 0x208   ; the ticks that EL0 has seen in this call
B_TICKING       EQU 0x210   ; nonzero: the timer runs
B_SPSR          EQU 0x218   ; PSTATE at EL0 besides NZCV
B_SYNC          EQU 0x220   ; nonzero: new code has to be cleaned from the data cache, and the instruction cache told
B_NEXT          EQU 0x228   ; the next free page for a table, guest-physical (the host sets it back)
B_GICD          EQU 0x230   ; (set by the host before the processor starts)
B_GICR          EQU 0x238
B_SPI           EQU 0x240   ; the SPI that calls this processor back
B_FREQUENCY     EQU 0x248   ; CNTFRQ_EL0, with the first "done", which says that the processor has started
; Counted here
B_FILLS         EQU 0x250   ; faults answered here,
B_AROUND        EQU 0x258   ; pages mapped beside those that faulted,
B_TABLES        EQU 0x260   ; tables made,
B_TICKS         EQU 0x268   ; and interrupts of the timer that EL0 went on after
; With stretches on several CPUs, one word per engine in a page of the partition's
B_CACHE_WORDS   EQU 0x270   ; first word, or zero without the traps for cache maintenance
B_CACHE_END     EQU 0x278   ; just past the last
; An exception at EL1, which is a failure: its vector, ESR, ELR, FAR and SPSR
B_BAD           EQU 0x280
B_SCRATCH       EQU 0x300   ; (SP_EL1) EL0's registers while a fault is answered
B_FLUSH_LIST    EQU 0x400

S_GO            EQU 1
S_DONE          EQU 2
R_SYSCALL       EQU 1       ; SVC
R_FAULT         EQU 2       ; an abort that the kernel's tables do not answer
R_SLICE         EQU 3       ; the slice is used up, or an interrupt waits, or the host called
R_OTHER         EQU 4       ; any other exception of EL0's: the instruction at the pc is the host's to run
R_POPULATE      EQU 5       ; the physical page in B_FAR is in no 64 KiB that stage 2 has been given
R_TABLES        EQU 6       ; no page is left for a table
H_PARK          EQU 1       ; what HVC #1 says in X0: no call has come for long,
H_WAKE          EQU 2       ; the host's thread sleeps and what it waits for is there,
H_BAD           EQU 3       ; or an exception at EL1

; The kernel's page table entries
PTE_V           EQU 1
PTE_R           EQU 2
PTE_W           EQU 4
PTE_X           EQU 8
PTE_U           EQU 16
PTE_A           EQU 64
PTE_D           EQU 128

; (PHYSMAP, 0xFFFF_0000_0000_0000, is more than EQU takes)

; ---------------------------------------------------------------------------------------------------------------
; The vector table (VBAR_EL1)

        MACRO
        BAD     $vector
        msr     TPIDRRO_EL0, x17
        mov     x17, #$vector
        b       bad
        ALIGN   128
        MEND

        EXPORT  vectors
vectors
        BAD     0                       ; from EL1: nothing is expected
        BAD     1
        BAD     2
        BAD     3
        BAD     4
        BAD     5
        BAD     6
        BAD     7
        b       el0_sync
        ALIGN   128
        b       el0_irq
        ALIGN   128
        BAD     10                      ; FIQ and SError from EL0, and all of AArch32
        BAD     11
        BAD     12
        BAD     13
        BAD     14
        BAD     15

bad
        mrs     x16, TPIDR_EL1
        str     x17, [x16, #B_BAD]
        mrs     x17, ESR_EL1
        str     x17, [x16, #B_BAD + 8]
        mrs     x17, ELR_EL1
        str     x17, [x16, #B_BAD + 16]
        mrs     x17, FAR_EL1
        str     x17, [x16, #B_BAD + 24]
        mrs     x17, SPSR_EL1
        str     x17, [x16, #B_BAD + 32]
bad_again
        mov     x0, #H_BAD
        hvc     #1
        b       bad_again

; ---------------------------------------------------------------------------------------------------------------
; The processor's start, with the MMU on and the registers the host set: what is the processor's to say of itself,
; the GICv3's side of this processor, and then the loop.

        EXPORT  shim_start
shim_start
        mrs     x1, TPIDR_EL1
        ; SSBS, where there is one: stores that later loads may pass, as a process has it
        mrs     x2, ID_AA64PFR1_EL1
        ubfx    x2, x2, #4, #4
        cmp     x2, #0
        mov     x3, #0x1000
        csel    x3, x3, xzr, ne
        str     x3, [x1, #B_SPSR]
        ; CTR_EL0's IDC and DIC: whether new code needs nothing
        mrs     x2, CTR_EL0
        mvn     x2, x2
        ubfx    x2, x2, #28, #2
        str     x2, [x1, #B_SYNC]
        msr     TPIDRRO_EL0, xzr
        ; The distributor: affinity routing, both groups
        mrs     x9, ICC_SRE_EL1
        orr     x9, x9, #1
        msr     ICC_SRE_EL1, x9
        isb
        ldr     x2, [x1, #B_GICD]
        mov     w9, #0x13
        str     w9, [x2]
start_gicd
        ldr     w9, [x2]
        tbnz    w9, #31, start_gicd
start_gicr
        ldr     x3, [x1, #B_GICR]       ; the redistributor: awake, the virtual timer's PPI 27 in group 1 and enabled
        ldr     w9, [x3, #0x14]
        bic     w9, w9, #2
        str     w9, [x3, #0x14]
start_awake
        ldr     w9, [x3, #0x14]
        tbnz    w9, #2, start_awake
        add     x4, x3, #0x10, lsl #12
        ldr     w9, [x4, #0x80]
        orr     w9, w9, #0x8000000
        str     w9, [x4, #0x80]
        mov     w10, #0x80
        strb    w10, [x4, #0x41B]
        mov     w9, #0x8000000
        str     w9, [x4, #0x100]
        ; The SPI that calls this processor back (32 to 47): group 1, edge-triggered, routed here, enabled. What its
        ; words say of the other processors' SPIs is the same, whoever writes them.
        ldr     x5, [x1, #B_SPI]
        sub     x6, x5, #32
        mov     w7, #1
        lsl     w7, w7, w6
        mov     w9, #-1
        str     w9, [x2, #0x84]
        add     x9, x2, x5
        strb    w10, [x9, #0x400]
        mov     w9, #0xAAAAAAAA         ; (ICFGR: two bits each, the upper one says edge)
        str     w9, [x2, #0xC08]
        mrs     x9, MPIDR_EL1
        and     x9, x9, #0xFFFFFF
        add     x11, x2, #6, lsl #12
        str     x9, [x11, x5, lsl #3]
        str     w7, [x2, #0x104]
        mov     x9, #0xFF
        msr     ICC_PMR_EL1, x9
        msr     ICC_BPR1_EL1, xzr
        mov     x9, #1
        msr     ICC_IGRPEN1_EL1, x9
        dsb     sy
        isb
        mrs     x2, CNTFRQ_EL0
        str     x2, [x1, #B_FREQUENCY]
        mov     x2, #S_DONE
        stlr    x2, [x1]

; ---------------------------------------------------------------------------------------------------------------
; Waits for a call of the host's: spinning, and out of the machine when none has come for long

        EXPORT  shim_loop
shim_loop
        mrs     x1, TPIDR_EL1
        ldr     x2, [x1, #B_PARK]
loop_look
        ldar    x0, [x1]
        and     w3, w0, #0xFF
        cmp     w3, #S_GO
        b.eq    go
        yield
        subs    x2, x2, #1
        b.ne    loop_look
        msr     CNTV_CTL_EL0, xzr
        isb
        str     xzr, [x1, #B_TICKING]
        mov     x0, #H_PARK
        hvc     #1
        b       shim_loop

; A call: the guest's code from the registers at B_REGS, until something ends it
go
        ldr     x2, [x1, #B_TTBR0]
        mrs     x3, TTBR0_EL1
        cmp     x2, x3
        b.eq    go_space
        msr     TTBR0_EL1, x2
        isb
go_space
        ubfx    x2, x0, #8, #8
        cbnz    x2, go_asked
go_flushed
        str     xzr, [x1, #B_SEEN]
        ldr     x2, [x1, #B_TICKING]
        cbz     x2, go_tick
go_ticking
        ldr     x0, [x1, #B_REGS]
        ; (the lines that the kernel reads and writes at a system call, X0 to X15 and the pc's, to be this core's again by
        ; the time they are written)
        prfm    pstl1keep, [x0]
        prfm    pstl1keep, [x0, #64]
        prfm    pstl1keep, [x0, #256]
        add     x2, x0, #288
        ldp     q0, q1, [x2]
        ldp     q2, q3, [x2, #32]
        ldp     q4, q5, [x2, #64]
        ldp     q6, q7, [x2, #96]
        ldp     q8, q9, [x2, #128]
        ldp     q10, q11, [x2, #160]
        ldp     q12, q13, [x2, #192]
        ldp     q14, q15, [x2, #224]
        ldp     q16, q17, [x2, #256]
        ldp     q18, q19, [x2, #288]
        ldp     q20, q21, [x2, #320]
        ldp     q22, q23, [x2, #352]
        ldp     q24, q25, [x2, #384]
        ldp     q26, q27, [x2, #416]
        ldp     q28, q29, [x2, #448]
        ldp     q30, q31, [x2, #480]
        ldr     x2, [x0, #280]
        msr     TPIDR_EL0, x2
        ldr     w2, [x0, #272]
        msr     FPSR, x2
        ldr     x2, [x0, #264]          ; NZCV, and FPCR above it
        lsr     x3, x2, #32
        mrs     x4, FPCR
        cmp     x3, x4
        b.eq    go_fpcr
        msr     FPCR, x3
go_fpcr
        and     x2, x2, #0xF0000000
        ldr     x3, [x1, #B_SPSR]
        orr     x2, x2, x3
        msr     SPSR_EL1, x2
        ldr     x2, [x0, #256]
        msr     ELR_EL1, x2
        ldp     x30, x2, [x0, #240]
        msr     SP_EL0, x2
        ldp     x28, x29, [x0, #224]
        ldp     x26, x27, [x0, #208]
        ldp     x24, x25, [x0, #192]
        ldp     x22, x23, [x0, #176]
        ldp     x20, x21, [x0, #160]
        ldp     x18, x19, [x0, #144]
        ldp     x16, x17, [x0, #128]
        ldp     x14, x15, [x0, #112]
        ldp     x12, x13, [x0, #96]
        ldp     x10, x11, [x0, #80]
        ldp     x8, x9, [x0, #64]
        ldp     x6, x7, [x0, #48]
        ldp     x4, x5, [x0, #32]
        ldp     x2, x3, [x0, #16]
        ldp     x0, x1, [x0]
        eret

; The first call after the processor was away: the timer again
go_tick
        mrs     x2, CNTVCT_EL0
        ldr     x3, [x1, #B_TICK]
        add     x2, x2, x3
        msr     CNTV_CVAL_EL0, x2
        mov     x2, #1
        msr     CNTV_CTL_EL0, x2
        str     x2, [x1, #B_TICKING]
        b       go_ticking

; The host has taken pages out of the tables
go_flush
        dsb     ish
        cmp     x2, #1
        b.eq    go_flush_all
        ldr     x3, [x1, #B_FLUSH_PAGES]
        add     x4, x1, #B_FLUSH_LIST
go_flush_page
        ldr     x5, [x4], #8
        tlbi    vae1, x5
        subs    x3, x3, #1
        b.ne    go_flush_page
        b       go_flush_done
go_flush_all
        tlbi    vmalle1
go_flush_done
        dsb     nsh
        isb
        b       go_flushed

; ---------------------------------------------------------------------------------------------------------------
; EL0 has stopped. X0-X3 are the guest's and go to the scratch first.

el0_sync
        stp     x0, x1, [sp]
        stp     x2, x3, [sp, #16]
        mrs     x0, ESR_EL1
        lsr     x1, x0, #26
        cmp     x1, #0x15
        b.ne    el0_not_svc
        mov     x2, #R_SYSCALL
        b       leave
el0_not_svc
        mov     x3, #PTE_V :OR: PTE_R :OR: PTE_U :OR: PTE_A
        cmp     x1, #0x24
        b.eq    el0_data
        mov     x3, #PTE_V :OR: PTE_X :OR: PTE_U :OR: PTE_A
        cmp     x1, #0x20
        b.eq    el0_abort
        cmp     x1, #0x18               ; trapped MRS, MSR or system instruction
        b.eq    el0_trapped
el0_other
        mov     x2, #R_OTHER

; Out to the host, with the reason in X2 and ESR in X0
leave
        mrs     x1, TPIDR_EL1
        str     x2, [x1, #B_REASON]
        cmp     x2, #R_SYSCALL
        b.eq    leave_registers
        str     x0, [x1, #B_ESR]
        mrs     x0, FAR_EL1
leave_far
        str     x0, [x1, #B_FAR]
leave_registers
        ldr     x0, [x1, #B_REGS]
        ldp     x2, x3, [sp]
        stp     x2, x3, [x0]
        ldp     x2, x3, [sp, #16]
        stp     x2, x3, [x0, #16]
        stp     x4, x5, [x0, #32]
        stp     x6, x7, [x0, #48]
        stp     x8, x9, [x0, #64]
        stp     x10, x11, [x0, #80]
        stp     x12, x13, [x0, #96]
        stp     x14, x15, [x0, #112]
        stp     x16, x17, [x0, #128]
        stp     x18, x19, [x0, #144]
        stp     x20, x21, [x0, #160]
        stp     x22, x23, [x0, #176]
        stp     x24, x25, [x0, #192]
        stp     x26, x27, [x0, #208]
        stp     x28, x29, [x0, #224]
        mrs     x2, SP_EL0
        stp     x30, x2, [x0, #240]
        mrs     x2, ELR_EL1
        str     x2, [x0, #256]
        mrs     x2, SPSR_EL1
        and     x2, x2, #0xF0000000
        mrs     x3, FPCR
        orr     x2, x2, x3, lsl #32
        str     x2, [x0, #264]
        mrs     x2, FPSR
        str     w2, [x0, #272]
        mrs     x2, TPIDR_EL0
        str     x2, [x0, #280]
        add     x2, x0, #288
        stp     q0, q1, [x2]
        stp     q2, q3, [x2, #32]
        stp     q4, q5, [x2, #64]
        stp     q6, q7, [x2, #96]
        stp     q8, q9, [x2, #128]
        stp     q10, q11, [x2, #160]
        stp     q12, q13, [x2, #192]
        stp     q14, q15, [x2, #224]
        stp     q16, q17, [x2, #256]
        stp     q18, q19, [x2, #288]
        stp     q20, q21, [x2, #320]
        stp     q22, q23, [x2, #352]
        stp     q24, q25, [x2, #384]
        stp     q26, q27, [x2, #416]
        stp     q28, q29, [x2, #448]
        stp     q30, q31, [x2, #480]
leave_done ldr     x2, [x1, #B_REASON]
        ldr     x3, [x1, #B_SEEN]
        lsl     x2, x2, #8
        orr     x2, x2, x3, lsl #16
        orr     x2, x2, #S_DONE
        stlr    x2, [x1]
        ; (this side writes its word and then reads the host's, and the host likewise: one of them sees the other)
        dmb     ish
        ldr     w2, [x1, #B_HOST_SLEEPS]
        cbz     w2, shim_loop
        mov     x0, #H_WAKE
        hvc     #1
        b       shim_loop

; ---------------------------------------------------------------------------------------------------------------
; An interrupt: the timer's, which ends the slice or looks whether an interrupt waits for the guest's CPU, or the
; host's, which ends the slice

el0_irq
        stp     x0, x1, [sp]
        stp     x2, x3, [sp, #16]
        mrs     x1, TPIDR_EL1
        mrs     x0, ICC_IAR1_EL1
        and     x2, x0, #0xFFFFFF
        cmp     x2, #1020
        b.hs    irq_back
        cmp     x2, #27
        b.ne    irq_slice
        mrs     x2, CNTVCT_EL0          ; the next tick (and the timer lets go of this one before it is ended)
        ldr     x3, [x1, #B_TICK]
        add     x2, x2, x3
        msr     CNTV_CVAL_EL0, x2
        isb
        ldr     x2, [x1, #B_SEEN]
        add     x2, x2, #1
        str     x2, [x1, #B_SEEN]
        ldr     x3, [x1, #B_SLICE]
        cmp     x2, x3
        b.hs    irq_slice
        ldr     x3, [x1, #B_IRQ_WORD]
        cbz     x3, irq_again
        ldr     w3, [x3]
        cbnz    w3, irq_slice
irq_again
        msr     ICC_EOIR1_EL1, x0
        ldr     x2, [x1, #B_TICKS]
        add     x2, x2, #1
        str     x2, [x1, #B_TICKS]
irq_back
        ldp     x0, x1, [sp]
        ldp     x2, x3, [sp, #16]
        eret
irq_slice
        msr     ICC_EOIR1_EL1, x0
        mov     x0, #0
        mov     x2, #R_SLICE
        b       leave

; ---------------------------------------------------------------------------------------------------------------
; An abort from EL0: ESR in X0, what the kernel's entry must have in X3

el0_data
        tbz     x0, #6, el0_abort       ; WnR: a store, unless it is cache maintenance
        tbnz    x0, #8, el0_abort
        mov     x3, #PTE_V :OR: PTE_W :OR: PTE_U :OR: PTE_A :OR: PTE_D
el0_abort
        ubfx    x1, x0, #2, #4          ; a translation, access flag or permission fault; anything else is the host's
        sub     x1, x1, #1
        cmp     x1, #2
        b.hi    el0_other
        stp     x4, x5, [sp, #32]
        stp     x6, x7, [sp, #48]
        stp     x8, x9, [sp, #64]
        stp     x10, x11, [sp, #80]
        stp     x12, x13, [sp, #96]
        stp     x14, x15, [sp, #112]
        str     x30, [sp, #128]
        bl      abort_address           ; X4: the address, a data access's without its top byte
        lsr     x5, x4, #48
        cbnz    x5, abort_kernel
        mrs     x5, TPIDR_EL1
        ldr     x6, [x5, #B_KTABLE]     ; X6: the kernel's table, X9: this machine's, both by address
        ldr     x7, [x5, #B_KPHYS]
        ldr     x8, [x5, #B_KLIMIT]
        ldr     x9, [x5, #B_TTBR0]
        movz    x10, #0xFFFF, lsl #48   ; the physical map
        and     x9, x9, #0x0000FFFFFFFFF000
        orr     x9, x9, x10

        ; The three levels of tables, where both have the same nine bits of the address for an index: the kernel's entry
        ; must be a table's (V alone of V, R, W and X), and this machine's is made where there is none
        MACRO
        LEVEL   $shift
        ubfx    x11, x4, #$shift, #9
        ldr     x12, [x6, x11, lsl #3]
        and     x13, x12, #0xF
        cmp     x13, #PTE_V
        b.ne    abort_kernel
        ubfx    x12, x12, #10, #44
        lsl     x12, x12, #12
        cmp     x12, x8
        b.hs    abort_kernel
        add     x6, x7, x12
        add     x11, x9, x11, lsl #3
        ldr     x12, [x11]
        tbnz    x12, #0, %f1
        ldr     x12, [x5, #B_NEXT]
        ldr     x13, [x5, #B_LAST]
        cmp     x12, x13
        b.hs    abort_tables
        bl      new_table
        str     x12, [x11]
1
        and     x12, x12, #0x0000FFFFFFFFF000
        orr     x9, x12, x10
        MEND

        LEVEL   39
        LEVEL   30
        LEVEL   21
        ldr     x30, [sp, #128]

        ; The page itself
        ubfx    x11, x4, #12, #9
        ldr     x12, [x6, x11, lsl #3]
        bics    xzr, x3, x12
        b.ne    abort_kernel_leaf
        and     x13, x12, #PTE_R :OR: PTE_W
        cmp     x13, #PTE_W
        b.eq    abort_kernel_leaf
        ubfx    x13, x12, #10, #44
        lsl     x13, x13, #12
        cmp     x13, x8
        b.hs    abort_kernel_leaf
        ldr     x14, [x5, #B_POPULATED]
        lsr     x15, x13, #16
        ldrb    w15, [x14, x15]
        cbz     w15, abort_populate
        ldr     x3, [x5, #B_KDESC]
        ldr     x15, [x9, x11, lsl #3]  ; what was there
        ; (X1: the descriptor's permissions)
        MACRO
        PERMISSIONS
        mov     x1, #0x80               ; AP: EL0 may not access it as data (code alone)
        tbz     x12, #1, %f1            ; R
        mov     x1, #0xC0               ; may read it
        tbz     x12, #2, %f1            ; W
        tbz     x12, #7, %f1            ; D
        mov     x1, #0x40               ; may write it
1
        tbnz    x12, #3, %f2            ; X
        orr     x1, x1, #0x40000000000000
2
        add     x13, x13, x3
        orr     x13, x13, x1
        MEND
        PERMISSIONS
        str     x13, [x9, x11, lsl #3]
        tbz     x15, #0, abort_was_none
        ; A descriptor with less was there, and the TLB may have it
        dsb     ishst
        ldr     x15, [x5, #B_TTBR0]
        and     x15, x15, #0xFFFF000000000000
        orr     x15, x15, x4, lsr #12
        tlbi    vae1, x15
        dsb     nsh
        isb
abort_was_none
        ldr     x15, [x5, #B_SYNC]
        cbnz    x15, abort_sync

        ; The pages beside it, of the same 64 KiB, that the kernel has mapped and the guest has used before
        and     x11, x11, #0x1F0
        add     x9, x9, x11, lsl #3
        add     x6, x6, x11, lsl #3
        mov     x2, #16
        mov     x4, #0
abort_around
        ldr     x15, [x9], #8
        ldr     x12, [x6], #8
        cbnz    x15, abort_around_next
        mov     x15, #PTE_V :OR: PTE_U :OR: PTE_A
        bics    xzr, x15, x12
        b.ne    abort_around_next
        and     x13, x12, #PTE_R :OR: PTE_W :OR: PTE_X
        cbz     x13, abort_around_next
        and     x13, x13, #PTE_R :OR: PTE_W
        cmp     x13, #PTE_W
        b.eq    abort_around_next
        ubfx    x13, x12, #10, #44
        lsl     x13, x13, #12
        cmp     x13, x8
        b.hs    abort_around_next
        lsr     x15, x13, #16
        ldrb    w15, [x14, x15]
        cbz     w15, abort_around_next
        PERMISSIONS
        str     x13, [x9, #-8]
        add     x4, x4, #1
abort_around_next
        subs    x2, x2, #1
        b.ne    abort_around
        ldr     x2, [x5, #B_AROUND]
        add     x2, x2, x4
        str     x2, [x5, #B_AROUND]

abort_done
        dsb     ishst
        ldr     x2, [x5, #B_FILLS]
        add     x2, x2, #1
        str     x2, [x5, #B_FILLS]
        ldp     x4, x5, [sp, #32]
        ldp     x6, x7, [sp, #48]
        ldp     x8, x9, [sp, #64]
        ldp     x10, x11, [sp, #80]
        ldp     x12, x13, [sp, #96]
        ldp     x14, x15, [sp, #112]
        ldp     x0, x1, [sp]
        ldp     x2, x3, [sp, #16]
        eret

; Where the caches need to be told of new code (CTR_EL0 without IDC and DIC): the kernel may have written the page
; through the data cache since its code was last here. One page at a time, with nothing mapped beside it.
abort_sync
        tbnz    x13, #54, abort_done    ; (not executable)
        and     x13, x13, #0x0000FFFFFFFFF000
        orr     x13, x13, x10
        add     x15, x13, #1, lsl #12
abort_sync_line
        dc      cvau, x13
        add     x13, x13, #16
        cmp     x13, x15
        b.lo    abort_sync_line
        dsb     ish
        ic      iallu
        dsb     nsh
        isb
        b       abort_done

; The kernel has no such page for the access: the fault is its own to answer
abort_kernel
        mov     x2, #R_FAULT
        b       abort_leave
abort_kernel_leaf
        mov     x2, #R_FAULT
        b       abort_leave
abort_tables
        mov     x2, #R_TABLES
abort_leave
        mrs     x1, TPIDR_EL1
        str     x2, [x1, #B_REASON]
        mrs     x0, ESR_EL1
        str     x0, [x1, #B_ESR]
        mrs     x0, FAR_EL1
abort_leave_far
        ldr     x30, [sp, #128]
        ldp     x4, x5, [sp, #32]
        ldp     x6, x7, [sp, #48]
        ldp     x8, x9, [sp, #64]
        ldp     x10, x11, [sp, #80]
        ldp     x12, x13, [sp, #96]
        ldp     x14, x15, [sp, #112]
        b       leave_far
abort_populate
        mov     x2, #R_POPULATE
        mrs     x1, TPIDR_EL1
        str     x2, [x1, #B_REASON]
        str     x0, [x1, #B_ESR]
        mov     x0, x13
        b       abort_leave_far

; A table: the page at X12 (guest-physical) taken and cleared, and its descriptor to X12. Changes X13 to X15.
new_table
        add     x13, x12, #1, lsl #12
        str     x13, [x5, #B_NEXT]
        ldr     x13, [x5, #B_TABLES]
        add     x13, x13, #1
        str     x13, [x5, #B_TABLES]
        orr     x13, x12, x10
        mov     x14, #64
new_table_clear
        stp     xzr, xzr, [x13]
        stp     xzr, xzr, [x13, #16]
        stp     xzr, xzr, [x13, #32]
        stp     xzr, xzr, [x13, #48]
        add     x13, x13, #64
        subs    x14, x14, #1
        b.ne    new_table_clear
        dmb     ishst
        orr     x12, x12, #3
        ret

; ---------------------------------------------------------------------------------------------------------------
; With stretches on several CPUs, UCT and UCI are clear. Give EL0 the engine's CTR_EL0 and tell every engine of
; IC IVAU here, without an exit for each cache line. Leave other instructions and machines that need explicit
; hardware cache maintenance to the engine as before.
el0_system
        mrs     x3, TPIDR_EL1
        ldr     x2, [x3, #B_CACHE_WORDS]
        cbz     x2, el0_other
        ; ISS without Rt: Op0 : Op2 : Op1 : CRn : 00000 : CRm : Direction
        ubfx    x1, x0, #0, #22
        bic     x1, x1, #0x3E0
        movz    x3, #0xC001
        movk    x3, #0x32, lsl #16
        cmp     x1, x3                  ; MRS Xt, CTR_EL0
        b.eq    cache_register
        mrs     x3, TPIDR_EL1
        ldr     x3, [x3, #B_SYNC]
        cbnz    x3, el0_other
        movz    x3, #0xDC0A
        movk    x3, #0x12, lsl #16
        cmp     x1, x3                  ; IC IVAU, Xt
        b.eq    cache_announce
        add     x3, x3, #12
        cmp     x1, x3                  ; DC CVAU, Xt
        b.ne    el0_other

; Read or write Rt through the scratch area. X0-X3 are there already, and the last slot stands for XZR.
cache_register
        stp     x4, x5, [sp, #32]
        stp     x6, x7, [sp, #48]
        stp     x8, x9, [sp, #64]
        stp     x10, x11, [sp, #80]
        stp     x12, x13, [sp, #96]
        stp     x14, x15, [sp, #112]
        stp     x16, x17, [sp, #128]
        stp     x18, x19, [sp, #144]
        stp     x20, x21, [sp, #160]
        stp     x22, x23, [sp, #176]
        stp     x24, x25, [sp, #192]
        stp     x26, x27, [sp, #208]
        stp     x28, x29, [sp, #224]
        stp     x30, xzr, [sp, #240]
        ubfx    x1, x0, #5, #5
        tbz     x0, #0, cache_clean
        movz    w2, #0xC004
        movk    w2, #0x8444, lsl #16    ; as in CpuEngine.RareSystem, neither DIC nor IDC
        str     x2, [sp, x1, lsl #3]
cache_restore ldp     x4, x5, [sp, #32]
        ldp     x6, x7, [sp, #48]
        ldp     x8, x9, [sp, #64]
        ldp     x10, x11, [sp, #80]
        ldp     x12, x13, [sp, #96]
        ldp     x14, x15, [sp, #112]
        ldp     x16, x17, [sp, #128]
        ldp     x18, x19, [sp, #144]
        ldp     x20, x21, [sp, #160]
        ldp     x22, x23, [sp, #176]
        ldp     x24, x25, [sp, #192]
        ldp     x26, x27, [sp, #208]
        ldp     x28, x29, [sp, #224]
        ldr     x30, [sp, #240]
        b       cache_done

cache_clean
        ; IDC: nothing to clean, but EL0 must be allowed to read the address. A JIT may clean through an alias
        ; that has never faulted into the machine's tables. Check the kernel's entries, without mapping anything.
        ; The engine handles a missing permission or accessed bit with the registers and pc as they were.
        ldr     x1, [sp, x1, lsl #3]
        lsr     x2, x1, #48
        cbnz    x2, el0_other
        mrs     x2, TPIDR_EL1
        ldr     x3, [x2, #B_KTABLE]
        ldr     x4, [x2, #B_KLIMIT]
        ldr     x2, [x2, #B_KPHYS]
        mov     x5, #39
clean_level
        lsr     x6, x1, x5
        and     x6, x6, #511
        ldr     x6, [x3, x6, lsl #3]
        ubfx    x3, x6, #10, #44
        lsl     x3, x3, #12
        cmp     x3, x4
        b.hs    clean_miss
        cmp     x5, #12
        b.eq    clean_leaf
        and     x6, x6, #0xF
        cmp     x6, #PTE_V
        b.ne    clean_miss
        add     x3, x2, x3
        sub     x5, x5, #9
        b       clean_level
clean_leaf
        mov     x3, #PTE_V :OR: PTE_R :OR: PTE_U :OR: PTE_A
        bics    xzr, x3, x6
        b.ne    clean_miss
        ldp     x4, x5, [sp, #32]
        ldr     x6, [sp, #48]
        b       cache_done
clean_miss
        ldp     x4, x5, [sp, #32]
        ldr     x6, [sp, #48]
        b       el0_other

cache_announce
        ; DIC: only the engines cache code. Publish all preceding writes even when the word was already set.
        mrs     x3, TPIDR_EL1
        ldr     x3, [x3, #B_CACHE_END]
        mov     w1, #1
cache_next
        stlr    w1, [x2]
        add     x2, x2, #4
        cmp     x2, x3
        b.lo    cache_next
cache_done
        mrs     x1, ELR_EL1
        add     x1, x1, #4
        msr     ELR_EL1, x1
        b       irq_back

; ---------------------------------------------------------------------------------------------------------------
; The address of an abort from EL0, to X4. Android tags data pointers, and TCR_EL1 has TBI0 and TBID0 for them
; (Arm64Machine.cs): a data access of EL0's ignores the top byte of its address, and FAR_EL1 has that byte all the
; same. The kernel's tables, this machine's and TLBI are asked without it. An instruction's address keeps its top
; byte: nothing is mapped there, and the fault is the kernel's. X3 is what the kernel's entry must have, with PTE_X
; for an instruction abort. (At the shim's end: the rest of its code is where it is without this.)
abort_address
        mrs     x4, FAR_EL1
        tbnz    x3, #3, abort_address_kept
        and     x4, x4, #0x00FFFFFFFFFFFFFF
abort_address_kept
        ret

; ---------------------------------------------------------------------------------------------------------------
; A trapped MRS, MSR or system instruction of EL0's, ESR in X0. Android reads its clock all the time, by the vDSO:
; MRS Xt, CNTVCT_EL0. Where the guest's counter is that clock (B_CLOCK), the read is answered here, and does not
; leave the machine: this processor's own counter as nanoseconds, and what the host found the clock to read where
; the counter is zero. The host's clock and this counter count the same ticks, and the bias is what the host found
; at the latest, so the clock here is never behind the kernel's. Neither is a read less than the one before it, or
; the same: the engine reads the clock too (a stretch on its own code), by the host's clock alone.
; (At the shim's end, as abort_address is, and the box's words for it here: the code before is where it is without
; this, and so is every line of it.)

; In the box, behind B_BAD: what the host says of the clock, and what each side says
B_CLOCK         EQU 0x2C0   ; nonzero: a read of EL0's is answered here, by the three words behind this one
B_CLOCK_BIAS    EQU 0x2C8   ; what the clock reads where this processor's counter is zero
B_CLOCK_DENOM   EQU 0x2D0   ; the counter's ticks are nanoseconds times this, by the numerator behind it
B_CLOCK_NUMER   EQU 0x2D8
B_CLOCK_RAW     EQU 0x2E0   ; the counter as it was read last: for EL0, or as a call asked for it alone (go_asked)
B_CLOCK_READS   EQU 0x2E8   ; reads answered here
B_CLOCK_LAST    EQU 0x2F0   ; what the clock read last, here or in the engine: it never reads that again, or less

el0_trapped
        ubfx    x1, x0, #0, #22         ; ISS without Rt, as el0_system has it
        bic     x1, x1, #0x3E0
        movz    x2, #0xF801
        movk    x2, #0x34, lsl #16
        cmp     x1, x2                  ; MRS Xt, CNTVCT_EL0
        b.ne    el0_system
        mrs     x3, TPIDR_EL1
        ldr     x2, [x3, #B_CLOCK]
        cbz     x2, el0_system
        stp     x4, x5, [sp, #32]       ; (as cache_register)
        stp     x6, x7, [sp, #48]
        stp     x8, x9, [sp, #64]
        stp     x10, x11, [sp, #80]
        stp     x12, x13, [sp, #96]
        stp     x14, x15, [sp, #112]
        stp     x16, x17, [sp, #128]
        stp     x18, x19, [sp, #144]
        stp     x20, x21, [sp, #160]
        stp     x22, x23, [sp, #176]
        stp     x24, x25, [sp, #192]
        stp     x26, x27, [sp, #208]
        stp     x28, x29, [sp, #224]
        stp     x30, xzr, [sp, #240]
        mrs     x4, CNTVCT_EL0
        str     x4, [x3, #B_CLOCK_RAW]  ; (for the host, which reads its clock when the machine is left)
        ldr     x5, [x3, #B_CLOCK_DENOM]
        ldr     x6, [x3, #B_CLOCK_NUMER]
        udiv    x7, x4, x5              ; (the whole multiples and the rest apart: nothing overflows)
        msub    x4, x7, x5, x4
        mul     x4, x4, x6
        udiv    x4, x4, x5
        madd    x4, x7, x6, x4
        ldr     x5, [x3, #B_CLOCK_BIAS]
        add     x4, x4, x5
        ldr     x5, [x3, #B_CLOCK_LAST]
        add     x5, x5, #1
        cmp     x4, x5
        csel    x2, x4, x5, hi
        str     x2, [x3, #B_CLOCK_LAST]
        ldr     x5, [x3, #B_CLOCK_READS]
        add     x5, x5, #1
        str     x5, [x3, #B_CLOCK_READS]
        ubfx    x1, x0, #5, #5
        str     x2, [sp, x1, lsl #3]
        b       cache_restore

; What a call asks for besides the guest's code (X2: bits 8 to 15 of B_STATE). 1 and 2 are flushes. 3 is this
; processor's counter and nothing else, for the host to compare with its own clock: none of the guest's code runs,
; and the call is done at once.
go_asked
        cmp     x2, #3
        b.ne    go_flush
        mrs     x2, CNTVCT_EL0
        str     x2, [x1, #B_CLOCK_RAW]
        mov     x2, #R_SLICE
        str     x2, [x1, #B_REASON]
        str     xzr, [x1, #B_SEEN]
        b       leave_done

        EXPORT  shim_end
shim_end
        END

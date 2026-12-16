; The code the measurements run inside the virtual machine: an EL1 shim (vectors, the calls into EL0, the handlers
; of SVC, of data aborts and of the virtual timer's interrupt) and the EL0 code they run. gen-guest.ps1 assembles it
; into Guest.g.cs; Program.cs says what each entry point is for.
;
; Every address is the same as virtual and as guest physical (Program.cs maps them so). TPIDR_EL1 holds the
; mailbox's address, a page that the host reads and writes while the virtual processor runs. An entry point (t_*)
; is started by the host with PC, PSTATE (EL1h, interrupts masked), SP_EL1 and X0-X3 set, and ends by writing to
; the "done" page, which is not mapped in the partition: that is an exit to the host, which then reads the mailbox.

        AREA    |.text|, CODE, READONLY, ALIGN=12

; The mailbox (Program.cs, Mailbox)
MB_STATE        EQU 0x000   ; the spinning loop's state: 1 go, 2 done, 3 quit
MB_SYS          EQU 0x008   ; a system call passed to the host: 1 asked, 2 answered
MB_SPINNING     EQU 0x010   ; counted up by t_cancel_spin
MB_SKIP         EQU 0x018   ; nonzero: an exception at EL1 is noted and skipped, not reported
MB_DONE_VA      EQU 0x020
MB_EXIT_VA      EQU 0x028
MB_REPORT_VA    EQU 0x030
MB_VEC          EQU 0x038   ; what an unexpected exception was: the vector, ESR, ELR, FAR, SPSR
MB_ESR          EQU 0x040
MB_ELR          EQU 0x048
MB_FAR          EQU 0x050
MB_SPSR         EQU 0x058
MB_PROBE_ESR    EQU 0x060   ; the ESR of an exception skipped under MB_SKIP
MB_FBASE        EQU 0x068   ; the pages that EL0 faults on and EL1 maps: where, how many bytes,
MB_FSIZE        EQU 0x070   ; the first of their level 3 descriptors,
MB_FL3          EQU 0x078   ; what a descriptor has besides the address,
MB_FATTR        EQU 0x080   ; and how many faults there were
MB_FCOUNT       EQU 0x088
MB_GICD_VA      EQU 0x090
MB_GICR_VA      EQU 0x098
MB_IRQ_INTERVAL EQU 0x0A0   ; the timer's period, in ticks of CNTVCT_EL0
MB_IRQ_LIMIT    EQU 0x0A8   ; how many interrupts before EL0 is stopped
MB_IRQ_COUNT    EQU 0x0B0
MB_IRQ_LAT      EQU 0x0B8   ; the sum of the ticks from the deadline to the handler
MB_IRQ_MAX      EQU 0x0C0
MB_IRQ_OTHER    EQU 0x0C8   ; the last interrupt that was not the timer's
MB_T0           EQU 0x0D0   ; CNTVCT_EL0 at the start and at the end of a measurement
MB_T1           EQU 0x0D8
MB_IRQ_LOG      EQU 0x0E0   ; where each interrupt's lateness goes, a word each; 0: nowhere
MB_KICKS        EQU 0x0E8   ; how many interrupts came that were not the timer's
MB_KICK_QUIT    EQU 0x0F0   ; nonzero: the next of them sends EL0 to SVC #1
MB_CTX          EQU 0x100   ; EL1's registers while EL0 runs (0x68 bytes)
MB_R0           EQU 0x200   ; results
MB_R1           EQU 0x208
MB_R2           EQU 0x210
MB_R3           EQU 0x218
MB_R4           EQU 0x220
MB_R5           EQU 0x228
MB_R6           EQU 0x230
MB_R7           EQU 0x238
MB_R8           EQU 0x240
MB_R9           EQU 0x248

; ---------------------------------------------------------------------------------------------------------------
; The vector table (VBAR_EL1): sixteen entries of 0x80 bytes

        EXPORT  vectors
vectors
        mov     x17, #0                 ; current EL with SP_EL0: synchronous
        b       unexpected
        ALIGN   128
        mov     x17, #1                 ; IRQ
        b       unexpected
        ALIGN   128
        mov     x17, #2                 ; FIQ
        b       unexpected
        ALIGN   128
        mov     x17, #3                 ; SError
        b       unexpected
        ALIGN   128
        b       el1_sync                ; current EL with SP_ELx: synchronous
        ALIGN   128
        mov     x17, #5
        b       unexpected
        ALIGN   128
        mov     x17, #6
        b       unexpected
        ALIGN   128
        mov     x17, #7
        b       unexpected
        ALIGN   128
        b       el0_sync                ; lower EL, AArch64: synchronous
        ALIGN   128
        b       el0_irq                 ; IRQ
        ALIGN   128
        mov     x17, #10
        b       unexpected
        ALIGN   128
        mov     x17, #11
        b       unexpected
        ALIGN   128
        mov     x17, #12                ; lower EL, AArch32
        b       unexpected
        ALIGN   128
        mov     x17, #13
        b       unexpected
        ALIGN   128
        mov     x17, #14
        b       unexpected
        ALIGN   128
        mov     x17, #15
        b       unexpected
        ALIGN   128

; An exception nothing expected (X17: its vector): noted in the mailbox for the host, which stops.
        EXPORT  unexpected
unexpected
        mrs     x16, TPIDR_EL1
        str     x17, [x16, #MB_VEC]
        mrs     x17, ESR_EL1
        str     x17, [x16, #MB_ESR]
        mrs     x17, ELR_EL1
        str     x17, [x16, #MB_ELR]
        mrs     x17, FAR_EL1
        str     x17, [x16, #MB_FAR]
        mrs     x17, SPSR_EL1
        str     x17, [x16, #MB_SPSR]
        ldr     x17, [x16, #MB_REPORT_VA]
        str     xzr, [x17]
unexpected_hang
        b       unexpected_hang

; The end of every entry point
        EXPORT  done
done
        mrs     x16, TPIDR_EL1
        ldr     x17, [x16, #MB_DONE_VA]
        str     xzr, [x17]
done_hang
        b       done_hang

; A synchronous exception at EL1: under MB_SKIP (the probes of HVC and SMC) its ESR is noted and the instruction
; skipped; otherwise it is unexpected.
el1_sync
        stp     x16, x17, [sp, #-16]!
        mrs     x16, TPIDR_EL1
        ldr     x17, [x16, #MB_SKIP]
        cbz     x17, el1_sync_bad
        mrs     x17, ESR_EL1
        str     x17, [x16, #MB_PROBE_ESR]
        mrs     x17, ELR_EL1
        add     x17, x17, #4
        msr     ELR_EL1, x17
        ldp     x16, x17, [sp], #16
        eret
el1_sync_bad
        ldp     x16, x17, [sp], #16
        mov     x17, #4
        b       unexpected

; ---------------------------------------------------------------------------------------------------------------
; EL0's way in and out
;
; call_el0: runs EL0 at X8 with X0-X7 (and X15) as they are, until it makes SVC #1; returns its X0. Keeps X19-X30
; and SP; anything else may change.
call_el0
        mrs     x9, TPIDR_EL1
        add     x9, x9, #MB_CTX
        stp     x19, x20, [x9, #0]
        stp     x21, x22, [x9, #16]
        stp     x23, x24, [x9, #32]
        stp     x25, x26, [x9, #48]
        stp     x27, x28, [x9, #64]
        stp     x29, x30, [x9, #80]
        mov     x10, sp
        str     x10, [x9, #96]
        msr     ELR_EL1, x8
        msr     SPSR_EL1, xzr           ; EL0t, nothing masked
        mov     x9, #0
        mov     x10, #0
        eret

; A synchronous exception from EL0: SVC #0 returns at once (the null system call), SVC #1 returns to call_el0's
; caller, SVC #3 is passed to the host through the mailbox; a data abort in the pages at MB_FBASE maps the page.
el0_sync
        stp     x16, x17, [sp, #-16]!
        mrs     x16, ESR_EL1
        lsr     x17, x16, #26           ; EC
        cmp     x17, #0x15              ; SVC from AArch64
        b.ne    el0_abort
        and     x16, x16, #0xFFFF
        cbz     x16, el0_svc_null
        cmp     x16, #1
        b.eq    el0_return
        cmp     x16, #3
        b.eq    el0_svc_host
        b       el0_sync_bad
el0_svc_null
        ldp     x16, x17, [sp], #16
        eret

el0_return
        mrs     x9, TPIDR_EL1
        add     x9, x9, #MB_CTX
        ldp     x19, x20, [x9, #0]
        ldp     x21, x22, [x9, #16]
        ldp     x23, x24, [x9, #32]
        ldp     x25, x26, [x9, #48]
        ldp     x27, x28, [x9, #64]
        ldp     x29, x30, [x9, #80]
        ldr     x10, [x9, #96]
        mov     sp, x10
        ret

el0_svc_host
        mrs     x17, TPIDR_EL1
        add     x17, x17, #MB_SYS
        mov     x16, #1
        stlr    x16, [x17]
el0_svc_host_wait
        ldar    x16, [x17]
        cmp     x16, #2
        b.ne    el0_svc_host_wait
        ldp     x16, x17, [sp], #16
        eret

el0_abort
        cmp     x17, #0x24              ; data abort from a lower EL
        b.ne    el0_sync_bad
        stp     x14, x15, [sp, #-16]!
        mrs     x17, TPIDR_EL1
        mrs     x16, FAR_EL1
        ldr     x15, [x17, #MB_FBASE]
        sub     x16, x16, x15
        ldr     x14, [x17, #MB_FSIZE]
        cmp     x16, x14
        b.hs    el0_abort_bad
        lsr     x16, x16, #12           ; the page
        add     x15, x15, x16, lsl #12  ; its address
        ldr     x14, [x17, #MB_FATTR]
        orr     x15, x15, x14           ; its descriptor
        ldr     x14, [x17, #MB_FL3]
        str     x15, [x14, x16, lsl #3]
        dsb     ishst                   ; (the descriptor was invalid, so no TLB holds it)
        ldr     x14, [x17, #MB_FCOUNT]
        add     x14, x14, #1
        str     x14, [x17, #MB_FCOUNT]
        ldp     x14, x15, [sp], #16
        ldp     x16, x17, [sp], #16
        eret
el0_abort_bad
        ldp     x14, x15, [sp], #16
el0_sync_bad
        mov     x17, #8
        b       unexpected

; The virtual timer's interrupt from EL0: notes how late it came, sets the next deadline and, at MB_IRQ_LIMIT,
; stops the timer and sends EL0 to SVC #1.
el0_irq
        stp     x16, x17, [sp, #-16]!
        stp     x14, x15, [sp, #-16]!
        stp     x12, x13, [sp, #-16]!
        mrs     x14, CNTVCT_EL0
        mrs     x16, ICC_IAR1_EL1
        mrs     x17, TPIDR_EL1
        and     x15, x16, #0xFFFFFF
        cmp     x15, #27                ; the virtual timer's PPI
        b.ne    el0_irq_other
        mrs     x15, CNTV_CVAL_EL0
        sub     x15, x14, x15
        ldr     x12, [x17, #MB_IRQ_LAT]
        add     x12, x12, x15
        str     x12, [x17, #MB_IRQ_LAT]
        ldr     x12, [x17, #MB_IRQ_MAX]
        cmp     x15, x12
        csel    x12, x15, x12, hi
        str     x12, [x17, #MB_IRQ_MAX]
        ldr     x12, [x17, #MB_IRQ_COUNT]
        ldr     x13, [x17, #MB_IRQ_LOG]
        cbz     x13, el0_irq_count
        str     x15, [x13, x12, lsl #3]
el0_irq_count
        add     x12, x12, #1
        str     x12, [x17, #MB_IRQ_COUNT]
        ldr     x13, [x17, #MB_IRQ_LIMIT]
        cmp     x12, x13
        b.hs    el0_irq_last
        ldr     x13, [x17, #MB_IRQ_INTERVAL]
        add     x13, x14, x13
        msr     CNTV_CVAL_EL0, x13
        b       el0_irq_eoi
el0_irq_last
        msr     CNTV_CTL_EL0, xzr
        adr     x13, el0_irq_exit
        msr     ELR_EL1, x13
el0_irq_eoi
        isb
        msr     ICC_EOIR1_EL1, x16
        b       el0_irq_ret
el0_irq_other
        str     x16, [x17, #MB_IRQ_OTHER]
        cmp     x15, #1020
        b.hs    el0_irq_ret             ; spurious: nothing to end
        ldr     x12, [x17, #MB_KICK_QUIT]
        cbz     x12, el0_irq_kicked
        adr     x13, el0_irq_exit
        msr     ELR_EL1, x13
el0_irq_kicked
        msr     ICC_EOIR1_EL1, x16
        ldr     x12, [x17, #MB_KICKS]
        add     x12, x12, #1
        str     x12, [x17, #MB_KICKS]
el0_irq_ret
        ldp     x12, x13, [sp], #16
        ldp     x14, x15, [sp], #16
        ldp     x16, x17, [sp], #16
        eret

; The GICv3 for this processor, as the host put it in the mailbox: the distributor on, the redistributor awake, the
; virtual timer's PPI enabled, the CPU interface open. Leaves the distributor in X2, the redistributor in X3 and its
; SGI and PPI frame in X4; X19 is the mailbox, X9 changes.
gic_init
        mrs     x9, ICC_SRE_EL1         ; the CPU interface through system registers
        orr     x9, x9, #1
        msr     ICC_SRE_EL1, x9
        isb
        ldr     x2, [x19, #MB_GICD_VA]  ; the distributor: affinity routing, both groups on
        mov     w9, #0x13
        str     w9, [x2]
gic_rwp
        ldr     w9, [x2]
        tbnz    w9, #31, gic_rwp
        ldr     x3, [x19, #MB_GICR_VA]  ; the redistributor: awake
        ldr     w9, [x3, #0x14]
        bic     w9, w9, #2
        str     w9, [x3, #0x14]
gic_wake
        ldr     w9, [x3, #0x14]
        tbnz    w9, #2, gic_wake
        add     x4, x3, #0x10, lsl #12       ; its SGI and PPI frame: INTID 27 in group 1, priority 0x80, enabled
        ldr     w9, [x4, #0x80]
        orr     w9, w9, #0x8000000
        str     w9, [x4, #0x80]
        mov     w9, #0x80
        strb    w9, [x4, #0x41B]
        mov     w9, #0x8000000
        str     w9, [x4, #0x100]
gic_rrwp
        ldr     w9, [x3]
        tbnz    w9, #3, gic_rrwp
        mov     x9, #0xFF
        msr     ICC_PMR_EL1, x9
        msr     ICC_BPR1_EL1, xzr
        mov     x9, #1
        msr     ICC_IGRPEN1_EL1, x9
        isb
        ret

; After gic_init: SGI 1 and SPI 32, edge-triggered and routed to this processor, enabled. Changes X5, X9 and X10.
kick_init
        ldr     w9, [x4, #0x80]         ; SGI 1: group 1, priority 0x80, enabled
        orr     w9, w9, #2
        str     w9, [x4, #0x80]
        mov     w10, #0x80
        strb    w10, [x4, #0x401]
        mov     w9, #2
        str     w9, [x4, #0x100]
        ldr     w9, [x2, #0x84]         ; SPI 32 likewise, by the distributor
        orr     w9, w9, #1
        str     w9, [x2, #0x84]
        strb    w10, [x2, #0x420]
        ldr     w9, [x2, #0xC08]
        orr     w9, w9, #2
        str     w9, [x2, #0xC08]
        mrs     x9, MPIDR_EL1
        and     x9, x9, #0xFFFFFF
        add     x5, x2, #6, lsl #12
        str     x9, [x5, #0x100]
        mov     w9, #1
        str     w9, [x2, #0x104]
        dsb     sy
        isb
        ret

; ---------------------------------------------------------------------------------------------------------------
; Entry points

; What the virtual processor is: CNTFRQ_EL0, MIDR_EL1, CurrentEL, ID_AA64MMFR0_EL1, ID_AA64PFR0_EL1, CTR_EL0,
; ID_AA64ISAR0_EL1, SCTLR_EL1, ID_AA64MMFR1_EL1, MPIDR_EL1. Also makes the instruction cache forget anything.
        EXPORT  t_info
t_info
        ic      iallu
        dsb     nsh
        isb
        mrs     x16, TPIDR_EL1
        mrs     x0, CNTFRQ_EL0
        str     x0, [x16, #MB_R0]
        mrs     x0, MIDR_EL1
        str     x0, [x16, #MB_R1]
        mrs     x0, CurrentEL
        str     x0, [x16, #MB_R2]
        mrs     x0, ID_AA64MMFR0_EL1
        str     x0, [x16, #MB_R3]
        mrs     x0, ID_AA64PFR0_EL1
        str     x0, [x16, #MB_R4]
        mrs     x0, CTR_EL0
        str     x0, [x16, #MB_R5]
        mrs     x0, ID_AA64ISAR0_EL1
        str     x0, [x16, #MB_R6]
        mrs     x0, SCTLR_EL1
        str     x0, [x16, #MB_R7]
        mrs     x0, ID_AA64MMFR1_EL1
        str     x0, [x16, #MB_R8]
        mrs     x0, MPIDR_EL1
        str     x0, [x16, #MB_R9]
        b       done

; X0 times a write to the "exit" page, which is not mapped: an exit to the host each, which steps over it.
        EXPORT  t_mmio_loop
t_mmio_loop
        mrs     x16, TPIDR_EL1
        ldr     x1, [x16, #MB_EXIT_VA]
        mrs     x2, CNTVCT_EL0
        str     x2, [x16, #MB_T0]
        EXPORT  t_mmio_insn
t_mmio_insn
        str     xzr, [x1]
        subs    x0, x0, #1
        b.ne    t_mmio_insn
        mrs     x2, CNTVCT_EL0
        str     x2, [x16, #MB_T1]
        b       done

; X0 times HVC #0 (or #1, or SMC #0) with X1 as the function in X0; the last X0 the call returns to MB_R0.
        EXPORT  t_hvc0_loop
t_hvc0_loop
        mrs     x19, TPIDR_EL1
        mov     x20, x0
        mov     x21, x1
        mrs     x2, CNTVCT_EL0
        str     x2, [x19, #MB_T0]
t_hvc0_next
        mov     x0, x21
        mov     x1, #0
        mov     x2, #0
        mov     x3, #0
        EXPORT  t_hvc0_insn
t_hvc0_insn
        hvc     #0
        subs    x20, x20, #1
        b.ne    t_hvc0_next
        str     x0, [x19, #MB_R0]
        mrs     x2, CNTVCT_EL0
        str     x2, [x19, #MB_T1]
        b       done

        EXPORT  t_hvc1_loop
t_hvc1_loop
        mrs     x19, TPIDR_EL1
        mov     x20, x0
        mov     x21, x1
        mrs     x2, CNTVCT_EL0
        str     x2, [x19, #MB_T0]
t_hvc1_next
        mov     x0, x21
        mov     x1, #0
        mov     x2, #0
        mov     x3, #0
        EXPORT  t_hvc1_insn
t_hvc1_insn
        hvc     #1
        subs    x20, x20, #1
        b.ne    t_hvc1_next
        str     x0, [x19, #MB_R0]
        mrs     x2, CNTVCT_EL0
        str     x2, [x19, #MB_T1]
        b       done

        EXPORT  t_smc0_loop
t_smc0_loop
        mrs     x19, TPIDR_EL1
        mov     x20, x0
        mov     x21, x1
        mrs     x2, CNTVCT_EL0
        str     x2, [x19, #MB_T0]
t_smc0_next
        mov     x0, x21
        mov     x1, #0
        mov     x2, #0
        mov     x3, #0
        EXPORT  t_smc0_insn
t_smc0_insn
        smc     #0
        subs    x20, x20, #1
        b.ne    t_smc0_next
        str     x0, [x19, #MB_R0]
        mrs     x2, CNTVCT_EL0
        str     x2, [x19, #MB_T1]
        b       done

; X0 times one of the instructions that a way into EL0 and back takes, X1 says which.
        EXPORT  t_sysreg
t_sysreg
        mrs     x19, TPIDR_EL1
        movn    x3, #0x8000, lsl #48    ; a deadline that does not come
        mrs     x9, CNTVCT_EL0
        str     x9, [x19, #MB_T0]
        cmp     x1, #0
        b.eq    t_sysreg_0
        cmp     x1, #1
        b.eq    t_sysreg_1
        cmp     x1, #2
        b.eq    t_sysreg_2
        cmp     x1, #3
        b.eq    t_sysreg_3
        cmp     x1, #4
        b.eq    t_sysreg_4
        cmp     x1, #5
        b.eq    t_sysreg_5
        cmp     x1, #6
        b.eq    t_sysreg_6
        cmp     x1, #7
        b.eq    t_sysreg_7
        cmp     x1, #8
        b.eq    t_sysreg_8
        cmp     x1, #9
        b.eq    t_sysreg_9
        cmp     x1, #10
        b.eq    t_sysreg_10
t_sysreg_0
        isb
        subs    x0, x0, #1
        b.ne    t_sysreg_0
        b       t_sysreg_end
t_sysreg_1
        mrs     x4, CNTVCT_EL0
        subs    x0, x0, #1
        b.ne    t_sysreg_1
        b       t_sysreg_end
t_sysreg_2
        msr     CNTV_CVAL_EL0, x3
        subs    x0, x0, #1
        b.ne    t_sysreg_2
        b       t_sysreg_end
t_sysreg_3
        msr     CNTV_CTL_EL0, xzr
        subs    x0, x0, #1
        b.ne    t_sysreg_3
        b       t_sysreg_end
t_sysreg_4
        msr     CNTV_CVAL_EL0, x3
        mov     x4, #1
        msr     CNTV_CTL_EL0, x4
        msr     CNTV_CTL_EL0, xzr
        subs    x0, x0, #1
        b.ne    t_sysreg_4
        b       t_sysreg_end
t_sysreg_5
        msr     TPIDR_EL0, xzr
        subs    x0, x0, #1
        b.ne    t_sysreg_5
        b       t_sysreg_end
t_sysreg_6
        msr     FPCR, xzr
        subs    x0, x0, #1
        b.ne    t_sysreg_6
        b       t_sysreg_end
t_sysreg_7
        mrs     x4, TTBR0_EL1
        subs    x0, x0, #1
        b.ne    t_sysreg_7
        b       t_sysreg_end
t_sysreg_8
        mrs     x4, ICC_IAR1_EL1
        subs    x0, x0, #1
        b.ne    t_sysreg_8
        b       t_sysreg_end
t_sysreg_9
        dmb     ish
        subs    x0, x0, #1
        b.ne    t_sysreg_9
        b       t_sysreg_end
t_sysreg_10
        yield
        subs    x0, x0, #1
        b.ne    t_sysreg_10
        b       t_sysreg_end
t_sysreg_end
        mrs     x9, CNTVCT_EL0
        str     x9, [x19, #MB_T1]
        b       done

; Reads a word of each of X1 pages from X0: the host maps each page into the partition when the read exits.
        EXPORT  t_s2_touch
t_s2_touch
        mrs     x16, TPIDR_EL1
        mrs     x2, CNTVCT_EL0
        str     x2, [x16, #MB_T0]
t_s2_next
        ldr     x2, [x0]
        add     x0, x0, #1, lsl #12
        subs    x1, x1, #1
        b.ne    t_s2_next
        mrs     x2, CNTVCT_EL0
        str     x2, [x16, #MB_T1]
        b       done

; EL0 makes X0 null system calls.
        EXPORT  t_svc_loop
t_svc_loop
        mrs     x19, TPIDR_EL1
        mrs     x2, CNTVCT_EL0
        str     x2, [x19, #MB_T0]
        adr     x8, el0_svc_loop
        bl      call_el0
        mrs     x2, CNTVCT_EL0
        str     x2, [x19, #MB_T1]
        b       done

; EL0 reads a word of each of X0 pages at MB_FBASE, which EL1 maps as each read faults; with X1 = 0 the pages are
; left as they are (mapped by the last run), otherwise they are unmapped first.
        EXPORT  t_fault_loop
t_fault_loop
        mrs     x19, TPIDR_EL1
        mov     x20, x0
        cbz     x1, t_fault_go
        ldr     x2, [x19, #MB_FL3]
        mov     x3, x0
t_fault_clear
        str     xzr, [x2], #8
        subs    x3, x3, #1
        b.ne    t_fault_clear
        dsb     ishst
        tlbi    vmalle1
        dsb     ish
        isb
t_fault_go
        str     xzr, [x19, #MB_FCOUNT]
        mrs     x2, CNTVCT_EL0
        str     x2, [x19, #MB_T0]
        ldr     x0, [x19, #MB_FBASE]
        mov     x1, x20
        adr     x8, el0_touch
        bl      call_el0
        mrs     x2, CNTVCT_EL0
        str     x2, [x19, #MB_T1]
        b       done

; Waits at EL1 for the host: MB_STATE 1 is answered with 2; 3 ends.
        EXPORT  t_spin_loop
t_spin_loop
        mrs     x19, TPIDR_EL1
        add     x1, x19, #MB_STATE
        mov     x2, #2
t_spin_wait
        ldar    x0, [x1]
        cmp     x0, #1
        b.eq    t_spin_go
        cmp     x0, #3
        b.ne    t_spin_wait
        b       done
t_spin_go
        stlr    x2, [x1]
        b       t_spin_wait

; EL0 makes X0 system calls that EL1 passes to the host through MB_SYS.
        EXPORT  t_svc_host
t_svc_host
        mrs     x19, TPIDR_EL1
        mrs     x2, CNTVCT_EL0
        str     x2, [x19, #MB_T0]
        adr     x8, el0_svc_host_loop
        bl      call_el0
        mrs     x2, CNTVCT_EL0
        str     x2, [x19, #MB_T1]
        b       done

; EL0 calls the function at X3 with X0-X2; what it returns goes to MB_R0.
        EXPORT  t_compute
t_compute
        mrs     x19, TPIDR_EL1
        mov     x15, x3
        mrs     x4, CNTVCT_EL0
        str     x4, [x19, #MB_T0]
        adr     x8, el0_call
        bl      call_el0
        str     x0, [x19, #MB_R0]
        mrs     x4, CNTVCT_EL0
        str     x4, [x19, #MB_T1]
        b       done

; Counts up in MB_SPINNING until the host stops the virtual processor.
        EXPORT  t_cancel_spin
t_cancel_spin
        mrs     x19, TPIDR_EL1
        add     x1, x19, #MB_SPINNING
        ldr     x0, [x1]
t_cancel_next
        add     x0, x0, #1
        str     x0, [x1]
        b       t_cancel_next

; The virtual timer, through the GICv3 the partition has: interrupts every MB_IRQ_INTERVAL ticks while EL0 counts
; X0 down, until MB_IRQ_LIMIT of them or the end of the count; what is left of the count goes to MB_R0.
        EXPORT  t_timer
t_timer
        mrs     x19, TPIDR_EL1
        mov     x20, x0
        bl      gic_init
        str     xzr, [x19, #MB_IRQ_COUNT]
        str     xzr, [x19, #MB_IRQ_LAT]
        str     xzr, [x19, #MB_IRQ_MAX]
        str     xzr, [x19, #MB_IRQ_OTHER]
        ldr     x9, [x19, #MB_IRQ_INTERVAL]
        mrs     x10, CNTVCT_EL0
        str     x10, [x19, #MB_T0]
        add     x10, x10, x9
        msr     CNTV_CVAL_EL0, x10
        mov     x9, #1
        msr     CNTV_CTL_EL0, x9
        isb
        mov     x0, x20
        adr     x8, el0_spin
        bl      call_el0
        str     x0, [x19, #MB_R0]
        mrs     x10, CNTVCT_EL0
        str     x10, [x19, #MB_T1]
        msr     CNTV_CTL_EL0, xzr
        b       done

; EL0 counts X0 down while the host asks for interrupts (WHvRequestInterrupt), SGI 1 or SPI 32. MB_STATE is 1 when they can come; MB_KICKS counts them.
        EXPORT  t_kick
t_kick
        mrs     x19, TPIDR_EL1
        mov     x20, x0
        bl      gic_init
        bl      kick_init
        str     xzr, [x19, #MB_KICKS]
        mov     x9, #1
        add     x10, x19, #MB_STATE
        stlr    x9, [x10]
        mov     x0, x20
        adr     x8, el0_spin
        bl      call_el0
        b       done

; Sleeps in WFI at EL1, with interrupts masked, until the host asks for an interrupt; the same words of the mailbox
; as t_kick.
        EXPORT  t_wfi
t_wfi
        mrs     x19, TPIDR_EL1
        bl      gic_init
        bl      kick_init
        str     xzr, [x19, #MB_KICKS]
        mov     x9, #1
        add     x10, x19, #MB_STATE
        stlr    x9, [x10]
t_wfi_next
        dsb     sy
        wfi
        mrs     x16, ICC_IAR1_EL1
        and     x15, x16, #0xFFFFFF
        cmp     x15, #1020
        b.hs    t_wfi_next
        str     x16, [x19, #MB_IRQ_OTHER]
        ldr     x12, [x19, #MB_KICKS]
        add     x12, x12, #1
        str     x12, [x19, #MB_KICKS]
        msr     ICC_EOIR1_EL1, x16
        isb
        ldr     x12, [x19, #MB_KICK_QUIT]
        cbz     x12, t_wfi_next
        b       done

; X0 times one TLB invalidation and the barriers behind it: X1 0 the page at X2 on this processor, 1 that page on
; every processor, 2 everything on this processor, 3 everything on every processor; 4 the instruction cache's line at
; X2 (IC IVAU, DSB ISH, ISB), as EL0 does it for new code.
        EXPORT  t_tlbi
t_tlbi
        mrs     x19, TPIDR_EL1
        mov     x3, x2
        lsr     x2, x2, #12
        mrs     x9, CNTVCT_EL0
        str     x9, [x19, #MB_T0]
        cbz     x1, t_tlbi_page
        cmp     x1, #4
        b.eq    t_tlbi_code
        cmp     x1, #2
        b.lo    t_tlbi_page_is
        b.eq    t_tlbi_all
t_tlbi_all_is
        tlbi    vmalle1is
        dsb     ish
        isb
        subs    x0, x0, #1
        b.ne    t_tlbi_all_is
        b       t_tlbi_end
t_tlbi_code
        ic      ivau, x3
        dsb     ish
        isb
        subs    x0, x0, #1
        b.ne    t_tlbi_code
        b       t_tlbi_end
t_tlbi_page
        tlbi    vae1, x2
        dsb     nsh
        isb
        subs    x0, x0, #1
        b.ne    t_tlbi_page
        b       t_tlbi_end
t_tlbi_page_is
        tlbi    vae1is, x2
        dsb     ish
        isb
        subs    x0, x0, #1
        b.ne    t_tlbi_page_is
        b       t_tlbi_end
t_tlbi_all
        tlbi    vmalle1
        dsb     nsh
        isb
        subs    x0, x0, #1
        b.ne    t_tlbi_all
t_tlbi_end
        mrs     x9, CNTVCT_EL0
        str     x9, [x19, #MB_T1]
        b       done

; X0 times: takes away the page at X3, whose descriptor is at X2, tells every processor, and waits until the
; processor that reads the page all the time (t_hammer) has faulted on it and mapped it again, which the count of
; faults at X1 says. It never would if the invalidation did not reach it.
        EXPORT  t_shootdown
t_shootdown
        mrs     x19, TPIDR_EL1
        lsr     x3, x3, #12
        mrs     x9, CNTVCT_EL0
        str     x9, [x19, #MB_T0]
t_shootdown_next
        ldar    x4, [x1]
        str     xzr, [x2]
        dsb     ishst
        tlbi    vae1is, x3
        dsb     ish
        isb
t_shootdown_wait
        ldar    x5, [x1]
        cmp     x5, x4
        b.eq    t_shootdown_wait
        subs    x0, x0, #1
        b.ne    t_shootdown_next
        mrs     x9, CNTVCT_EL0
        str     x9, [x19, #MB_T1]
        b       done

; EL0 reads the word at X0 until it is not zero.
        EXPORT  t_hammer
t_hammer
        mrs     x19, TPIDR_EL1
        str     xzr, [x19, #MB_FCOUNT]
        mov     x9, #1
        add     x10, x19, #MB_STATE
        stlr    x9, [x10]
        adr     x8, el0_hammer
        bl      call_el0
        b       done

; ---------------------------------------------------------------------------------------------------------------
; EL0

el0_hammer
        ldr     x2, [x0]
        cbz     x2, el0_hammer
        svc     #1

el0_svc_loop
        svc     #0
        subs    x0, x0, #1
        b.ne    el0_svc_loop
        svc     #1

el0_svc_host_loop
        svc     #3
        subs    x0, x0, #1
        b.ne    el0_svc_host_loop
        svc     #1

el0_touch
        ldr     x2, [x0]
        add     x0, x0, #1, lsl #12
        subs    x1, x1, #1
        b.ne    el0_touch
        svc     #1

el0_call
        blr     x15
        svc     #1

el0_spin
        subs    x0, x0, #1
        b.ne    el0_spin
el0_irq_exit
        svc     #1

; ---------------------------------------------------------------------------------------------------------------
; Functions that run the same in the host's process and at EL0 in the virtual machine (AAPCS64; they keep X18,
; Windows' TEB, and use no stack).

; X0 rounds of a dependent multiply and shift: what the processor does without memory.
        EXPORT  c_alu
c_alu
        movz    x1, #0x7C15
        movk    x1, #0x7F4A, lsl #16
        movk    x1, #0x79B9, lsl #32
        movk    x1, #0x9E37, lsl #48
        mov     x2, x0
        mov     x0, #1
c_alu_next
        eor     x0, x0, x0, lsr #29
        mul     x0, x0, x1
        add     x0, x0, x2
        subs    x2, x2, #1
        b.ne    c_alu_next
        ret

; X2 reads at random within the X1 bytes (a power of two) at X0, each address depending on what the last read
; found: the latency of memory, with the TLB missing as often as the size makes it.
        EXPORT  c_chase
c_chase
        sub     x4, x1, #1
        bic     x4, x4, #7
        movz    x5, #0x7F2D
        movk    x5, #0x4C95, lsl #16
        movk    x5, #0xF42D, lsl #32
        movk    x5, #0x5851, lsl #48
        movz    x7, #0x814F
        movk    x7, #0xF767, lsl #16
        movk    x7, #0x7B7E, lsl #32
        movk    x7, #0x1405, lsl #48
        mov     x6, #1
        mov     x3, #0
c_chase_next
        madd    x6, x6, x5, x7
        and     x8, x4, x6, lsr #16
        ldr     x9, [x0, x8]
        add     x3, x3, x9
        eor     x6, x6, x9
        subs    x2, x2, #1
        b.ne    c_chase_next
        mov     x0, x3
        ret

; X2 passes adding up the X1 bytes (a multiple of 16) at X0.
        EXPORT  c_seq
c_seq
        mov     x3, #0
c_seq_pass
        mov     x4, x0
        mov     x5, x1
c_seq_next
        ldp     x6, x7, [x4], #16
        add     x3, x3, x6
        add     x3, x3, x7
        subs    x5, x5, #16
        b.ne    c_seq_next
        subs    x2, x2, #1
        b.ne    c_seq_pass
        mov     x0, x3
        ret

; Reads the counter for X0 ticks and returns what was taken from it: the sum of the ticks between two reads more than
; X1 apart, and from bit 40 on how many there were.
        EXPORT  c_gaps
c_gaps
        mrs     x2, CNTVCT_EL0
        add     x3, x2, x0
        mov     x4, x2
        mov     x5, #0
        mov     x6, #0
c_gaps_next
        isb
        mrs     x7, CNTVCT_EL0
        sub     x8, x7, x4
        mov     x4, x7
        cmp     x8, x1
        b.ls    c_gaps_small
        add     x5, x5, x8
        add     x6, x6, #1
c_gaps_small
        cmp     x7, x3
        b.lo    c_gaps_next
        orr     x0, x5, x6, lsl #40
        ret

        EXPORT  code_end
code_end
        END

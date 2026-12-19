/* SPDX-License-Identifier: GPL-2.0-only */
/*
 * Just enough of the kernel to compile Linux's lib/strncpy_from_user.c and lib/strnlen_user.c, and arch/wasm's
 * mm/strncpy_from_user.c and mm/strnlen_user.c, on the host (difftest.c): the types and macros they use, and
 * get_user() as arch/wasm/include/asm/uaccess.h has it, through kw_user_addr(), which difftest.c simulates.
 * Every include of those files is this file (run.sh), but for asm/word-at-a-time.h, which is the tree's own.
 */
#ifndef KSTUB_H
#define KSTUB_H
#include <stddef.h>
#include <stdint.h>
#include <stdbool.h>

typedef uint8_t u8;
typedef uint16_t u16;
typedef uint32_t u32;
typedef uint64_t u64;

#define __user
#define __force
#define __chk_user_ptr(p) ((void)0)
#define likely(x) __builtin_expect(!!(x), 1)
#define unlikely(x) __builtin_expect(!!(x), 0)
#undef __always_inline
#define __always_inline inline __attribute__((always_inline))
#define __packed __attribute__((packed))
#define READ_ONCE(x) (*(const volatile __typeof__(x) *)&(x))
#define EXPORT_SYMBOL(x)
#define might_fault() do { } while (0)
#define should_fail_usercopy() 0
#define kasan_check_write(p, n) do { } while (0)
#define check_object_size(p, n, b) do { } while (0)
#define untagged_addr(a) (a)
/* arch/wasm: 4 KiB pages, user addresses below 1 << 48, 64-bit and little-endian */
#define TASK_SIZE (1UL << 48)
#define TASK_SIZE_MAX TASK_SIZE
#define PAGE_SIZE 4096UL
#define PAGE_MASK (~(PAGE_SIZE - 1))
#define CONFIG_64BIT 1
#define EFAULT 14
#define REPEAT_BYTE(x) ((~0ul / 0xff) * (x))
#define aligned_byte_mask(n) ((1UL << 8 * (n)) - 1)
#define min(a, b) ((a) < (b) ? (a) : (b))
#define can_do_masked_user_access() 0
#define masked_user_read_access_begin(s) NULL

/* asm-generic/access_ok.h */
static inline bool access_ok(const void *p, unsigned long size)
{
	unsigned long a = (unsigned long)p;

	return size <= TASK_SIZE_MAX && a <= TASK_SIZE_MAX - size;
}
#define user_read_access_begin(p, l) access_ok(p, l)
#define user_read_access_end() do { } while (0)

void *kw_user_addr(const void *uaddr, size_t len, bool write);
unsigned long raw_copy_from_user(void *to, const void *from, unsigned long n);

#define get_unaligned(p) ({ __typeof__(*(p)) __v; __builtin_memcpy(&__v, (p), sizeof(__v)); __v; })
#define put_unaligned(v, p) do { __typeof__(*(p)) __v = (v); __builtin_memcpy((p), &__v, sizeof(__v)); } while (0)

/* arch/wasm/include/asm/uaccess.h: an aligned access is one load through kw_user_addr(), another a copy */
static inline int __get_user_fn(size_t size, const void *from, void *to)
{
	if (likely(!((unsigned long)from & (size - 1)))) {
		const void *p = kw_user_addr(from, size, false);

		if (unlikely(!p))
			return -EFAULT;
		switch (size) {
		case 1: *(u8 *)to = READ_ONCE(*(const u8 *)p); return 0;
		case 2: *(u16 *)to = READ_ONCE(*(const u16 *)p); return 0;
		case 4: *(u32 *)to = READ_ONCE(*(const u32 *)p); return 0;
		case 8: *(u64 *)to = READ_ONCE(*(const u64 *)p); return 0;
		}
	}
	return unlikely(raw_copy_from_user(to, from, size)) ? -EFAULT : 0;
}

/* asm-generic/uaccess.h's __get_user(), for the sizes the files read; linux/uaccess.h's unsafe_get_user() */
#define __get_user(x, ptr) ({							\
	int __e;								\
	switch (sizeof(*(ptr))) {						\
	case 1: { u8 __x = 0; __e = __get_user_fn(1, ptr, &__x);		\
		(x) = *(__typeof__(*(ptr)) *)&__x; break; }			\
	case 8: { u64 __x = 0; __e = __get_user_fn(8, ptr, &__x);		\
		(x) = *(__typeof__(*(ptr)) *)&__x; break; }			\
	default: __builtin_trap();						\
	}									\
	__e;									\
})
#define unsafe_op_wrap(op, err) do { if (unlikely(op)) goto err; } while (0)
#define unsafe_get_user(x, p, e) unsafe_op_wrap(__get_user(x, p), e)
#endif

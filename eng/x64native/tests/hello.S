# The smallest x86-64 program: write(1, "hello from x86-64\n"), exit_group(0)
	.globl _start
	.text
_start:
	mov $1, %eax
	mov $1, %edi
	lea msg(%rip), %rsi
	mov $len, %edx
	syscall
	mov $231, %eax
	xor %edi, %edi
	syscall
	hlt
	.data
msg:	.ascii "hello from x86-64\n"
	.set len, . - msg

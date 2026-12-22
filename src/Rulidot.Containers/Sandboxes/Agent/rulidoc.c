// SPDX-License-Identifier: MIT
// rulidoc, rulidot-container (the c is runc's): the low-level part of Rulidot's container runtime, in the guest
// (docs/containers.md, The guest agent). Rulidot.Containers is the high-level part, on the host, and runs it over
// kwtty, as root on the base initramfs, or asks it where it is kept running (serve, below), to make a container's
// root in its machine and to run the container's processes in namespaces with that root: what runc does, as system
// calls of one process.
//
//   rulidoc prepare                  the steps on stdin, one a line, tab-separated, done in this order:
//       data DEV                     mounts the container's disk on /data as the base's init does at a boot
//       volume DEV N FRESH           mounts a volume's disk on /run/kw-ctr/vol/N (FRESH=1: emptied, marked for copy-up)
//       setup HOSTNAME ADDR          hosts, hostname and resolv.conf for the container; ADDR (may be empty), its
//                                    address on its network, is its hostname's, and the machine's on lo
//       host LINE                    a line more for the hosts file
//       mount TYPE SRC DST OPTS      a line of the container's mounts (tmpfs, bind, volume)
//       root IMAGE-ID [DEV OFF...]   the root: kept when it is unpacked from that image already; else the image's
//                                    layers (erofs images on DEV at those offsets, the lowest first) under an overlay
//     It prints what became of the root: "kept" (from before), "made" (its layers mounted the first time), "unpack"
//     (it is to be unpacked: there are no layers) or "no-layers" (its layers are recorded but not given). A step that
//     fails ends it with the step's exit code (10 data, 11 volume, 12 setup, 13 mounts, 14 root) and a message.
//   rulidoc start HOSTNAME EXEC...   the container's main process: new namespaces, its mounts, its root, then EXEC.
//                                    It tells the host on vsock (host port 1021, a line each): "init PID" once the
//                                    container's init runs its command (or has ended without), "ended" once the
//                                    init has ended, then "synced" once the file systems are synced, and it ends as
//                                    the init did
//   rulidoc exec PID EXEC...         a process in the namespaces and root of the container whose init is PID
//   rulidoc signal SIGNAL PID        sends a signal (a name, as kill -s takes it, or a number); exit code 3: PID has
//                                    ended already
//   rulidoc version                  the hash of the source it was built from
//   rulidoc serve [PORT]             the agent kept running, in a sandbox template (Sandboxes/Sandbox.cs, ServePort):
//                                    it listens on vsock PORT (1024) for the host (CID 2) alone, and runs what the
//                                    host asks there as the guest's kwtty would, on kwtty's frames (GuestProcess.cs,
//                                    Kwtty), on pipes or on a terminal of its own; rulidoc's own commands without an
//                                    exec, in a child of the session's process. It returns once it listens, the server
//                                    going on in the background
//
// EXEC is WORKDIR USER N ENV1..ENVN -- COMMAND ARGS...: USER is Docker's (NAME, UID, NAME:GROUP or UID:GID, looked up
// in the container's /etc/passwd and /etc/group; empty: root, as the agent is), and the process has no supplementary
// groups; HOME is the user's home unless the environment has one; the command is looked up in the environment's PATH;
// on a terminal the process leads a session of its own with the terminal as its controlling one.
//
// It uses no C library, as tests/guest/vdsotest does: a compiler alone builds it, for any host (eng/build-rulidoc.sh;
// static, AArch64, the guest's processor whatever the host's). What it does not do itself it leaves to the base's
// busybox: the copy of a new volume's content from the image (cp -a).

#ifndef RULIDOC_SOURCE
#define RULIDOC_SOURCE "unknown"
#endif
__attribute__((used)) static const char source_id[] = "rulidoc-source " RULIDOC_SOURCE;

typedef unsigned long u64;
typedef long s64;
typedef unsigned int u32;
typedef unsigned short u16;
typedef unsigned char u8;

// ---- system calls (arm64's numbers) ----

#define SYS_dup3 24
#define SYS_inotify_init1 26
#define SYS_inotify_add_watch 27
#define SYS_ioctl 29
#define SYS_mknodat 33
#define SYS_mkdirat 34
#define SYS_unlinkat 35
#define SYS_symlinkat 36
#define SYS_mount 40
#define SYS_statfs 43
#define SYS_faccessat 48
#define SYS_chdir 49
#define SYS_fchdir 50
#define SYS_chroot 51
#define SYS_fchownat 54
#define SYS_fchmodat 53
#define SYS_openat 56
#define SYS_close 57
#define SYS_pipe2 59
#define SYS_getdents64 61
#define SYS_read 63
#define SYS_write 64
#define SYS_sendfile 71
#define SYS_ppoll 73
#define SYS_newfstatat 79
#define SYS_sync 81
#define SYS_fsync 82
#define SYS_exit_group 94
#define SYS_unshare 97
#define SYS_kill 129
#define SYS_rt_sigaction 134
#define SYS_rt_sigprocmask 135
#define SYS_setgid 144
#define SYS_setuid 146
#define SYS_setsid 157
#define SYS_setgroups 159
#define SYS_sethostname 161
#define SYS_umask 166
#define SYS_getpid 172
#define SYS_socket 198
#define SYS_connect 203
#define SYS_sendto 206
#define SYS_recvfrom 207
#define SYS_clone 220
#define SYS_execve 221
#define SYS_wait4 260
#define SYS_prlimit64 261
#define SYS_setns 268
#define SYS_renameat2 276

#define AT_FDCWD (-100)
#define AT_SYMLINK_NOFOLLOW 0x100
#define AT_REMOVEDIR 0x200
#define O_RDONLY 0
#define O_WRONLY 01
#define O_RDWR 02
#define O_CREAT 0100
#define O_TRUNC 01000
#define O_DIRECTORY 040000
#define O_NOFOLLOW 0100000
#define O_CLOEXEC 02000000
#define O_PATH 010000000

#define MS_RDONLY 1
#define MS_NOSUID 2
#define MS_NODEV 4
#define MS_NOEXEC 8
#define MS_SYNCHRONOUS 16
#define MS_REMOUNT 32
#define MS_DIRSYNC 128
#define MS_NOATIME 1024
#define MS_NODIRATIME 2048
#define MS_BIND 4096
#define MS_MOVE 8192
#define MS_REC 16384
#define MS_PRIVATE (1 << 18)
#define MS_RELATIME (1 << 21)
#define MS_STRICTATIME (1 << 24)
#define MS_LAZYTIME (1 << 25)

#define CLONE_NEWNS 0x00020000
#define CLONE_NEWUTS 0x04000000
#define CLONE_NEWIPC 0x08000000
#define CLONE_NEWPID 0x20000000
#define SIGCHLD 17

#define S_IFMT 0170000
#define S_IFDIR 0040000
#define S_IFREG 0100000
#define S_IFLNK 0120000
#define S_IFCHR 0020000

static s64 sys6(long nr, u64 a, u64 b, u64 c, u64 d, u64 e, u64 f)
{
	register long x8 __asm__("x8") = nr;
	register u64 x0 __asm__("x0") = a, x1 __asm__("x1") = b, x2 __asm__("x2") = c;
	register u64 x3 __asm__("x3") = d, x4 __asm__("x4") = e, x5 __asm__("x5") = f;
	__asm__ volatile("svc #0" : "+r"(x0) : "r"(x8), "r"(x1), "r"(x2), "r"(x3), "r"(x4), "r"(x5) : "memory");
	return (s64)x0;
}
#define SYS1(n, a) sys6(n, (u64)(a), 0, 0, 0, 0, 0)
#define SYS2(n, a, b) sys6(n, (u64)(a), (u64)(b), 0, 0, 0, 0)
#define SYS3(n, a, b, c) sys6(n, (u64)(a), (u64)(b), (u64)(c), 0, 0, 0)
#define SYS4(n, a, b, c, d) sys6(n, (u64)(a), (u64)(b), (u64)(c), (u64)(d), 0, 0)
#define SYS5(n, a, b, c, d, e) sys6(n, (u64)(a), (u64)(b), (u64)(c), (u64)(d), (u64)(e), 0)

// (the compiler may call these for what the code below does with structures and arrays)
void *memset(void *to, int c, u64 n) { u8 *p = to; while (n--) *p++ = (u8)c; return to; }
void *memcpy(void *to, const void *from, u64 n) { u8 *p = to; const u8 *q = from; while (n--) *p++ = *q++; return to; }
void *memmove(void *to, const void *from, u64 n)
{
	u8 *p = to; const u8 *q = from;
	if (p < q) while (n--) *p++ = *q++;
	else { p += n; q += n; while (n--) *--p = *--q; }
	return to;
}

// ---- strings ----

static u64 len(const char *s) { u64 n = 0; while (s[n]) n++; return n; }
static int eq(const char *a, const char *b) { while (*a && *a == *b) a++, b++; return *a == *b; }
static int starts(const char *s, const char *prefix) { while (*prefix) if (*s++ != *prefix++) return 0; return 1; }
static int has(const char *s, char c) { for (; *s; s++) if (*s == c) return 1; return 0; }

// A number of decimal digits, all of the string; -1 otherwise
static s64 number(const char *s)
{
	if (!*s) return -1;
	s64 n = 0;
	for (; *s; s++)
	{
		if (*s < '0' || *s > '9' || n > 1000000000000L) return -1;
		n = n * 10 + (*s - '0');
	}
	return n;
}

// A string of a fixed buffer: what does not fit is cut, and the string says so (too_long)
struct str { char *p; u64 n, cap; int too_long; };
#define STR(name, size) static char name##_bytes[size]; struct str name = { name##_bytes, 0, size, 0 }; name##_bytes[0] = 0
static void add_n(struct str *b, const char *s, u64 n)
{
	for (u64 i = 0; i < n; i++)
	{
		if (b->n + 1 >= b->cap) { b->too_long = 1; break; }
		b->p[b->n++] = s[i];
	}
	b->p[b->n] = 0;
}
static void add(struct str *b, const char *s) { add_n(b, s, len(s)); }
static void add_number(struct str *b, u64 v)
{
	char d[24]; int n = 0;
	do d[n++] = (char)('0' + v % 10); while (v /= 10);
	while (n) add_n(b, &d[--n], 1);
}
static void clear(struct str *b) { b->n = 0; b->too_long = 0; b->p[0] = 0; }

// ---- output ----

static void write_all(int fd, const char *s, u64 n)
{
	while (n)
	{
		s64 w = SYS3(SYS_write, fd, s, n);
		if (w <= 0) return;
		s += w; n -= (u64)w;
	}
}
static void out(int fd, const char *s) { write_all(fd, s, len(s)); }

static const char *error_text(s64 e)
{
	switch (-e)
	{
	case 1: return "Operation not permitted";
	case 2: return "No such file or directory";
	case 5: return "I/O error";
	case 7: return "Argument list too long";
	case 8: return "Exec format error";
	case 12: return "Out of memory";
	case 13: return "Permission denied";
	case 16: return "Device or resource busy";
	case 17: return "File exists";
	case 19: return "No such device";
	case 20: return "Not a directory";
	case 21: return "Is a directory";
	case 22: return "Invalid argument";
	case 25: return "Not a tty";
	case 26: return "Text file busy";
	case 28: return "No space left on device";
	case 30: return "Read-only file system";
	case 36: return "File name too long";
	case 39: return "Directory not empty";
	case 40: return "Too many levels of symbolic links";
	case 74: return "Bad message (a checksum that does not match)";
	case 95: return "Operation not supported";
	case 110: return "Timed out";
	case 117: return "Structure needs cleaning";
	default: return "error";
	}
}

// What failed, and how, on stderr; then the exit
__attribute__((noreturn)) static void fail(int code, const char *what, const char *detail)
{
	STR(m, 1024);
	add(&m, what);
	if (detail) { add(&m, ": "); add(&m, detail); }
	add(&m, "\n");
	write_all(2, m.p, m.n);
	SYS1(SYS_exit_group, code);
	__builtin_unreachable();
}
__attribute__((noreturn)) static void fail_errno(int code, const char *what, const char *path, s64 e)
{
	STR(m, 1024);
	add(&m, what);
	if (path) { add(&m, " "); add(&m, path); }
	fail(code, m.p, error_text(e));
}

// ---- files ----

struct stat { u64 dev, ino; u32 mode, nlink, uid, gid; u64 rdev, pad1; s64 size; int blksize, pad2; s64 blocks; s64 times[6]; u32 unused[2]; };

static int stat_at(const char *path, struct stat *st, int follow)
{
	return SYS4(SYS_newfstatat, AT_FDCWD, path, st, follow ? 0 : AT_SYMLINK_NOFOLLOW) == 0;
}
static int is_dir(const char *path) { struct stat st; return stat_at(path, &st, 1) && (st.mode & S_IFMT) == S_IFDIR; }
static int exists(const char *path) { struct stat st; return stat_at(path, &st, 1); }
static int lexists(const char *path) { struct stat st; return stat_at(path, &st, 0); }

static s64 open_at(int dir, const char *path, int flags, int mode) { return SYS4(SYS_openat, dir, path, flags | O_CLOEXEC, mode); }
static s64 open_(const char *path, int flags, int mode) { return open_at(AT_FDCWD, path, flags, mode); }
static void close_(s64 fd) { if (fd >= 0) SYS1(SYS_close, fd); }

// A file's content, NUL-terminated (what does not fit is not read); -errno
static s64 read_file(const char *path, char *into, u64 cap)
{
	s64 fd = open_(path, O_RDONLY, 0);
	if (fd < 0) return fd;
	u64 n = 0;
	while (n + 1 < cap)
	{
		s64 r = SYS3(SYS_read, fd, into + n, cap - 1 - n);
		if (r <= 0) break;
		n += (u64)r;
	}
	close_(fd);
	into[n] = 0;
	return (s64)n;
}

static s64 write_file_at(int dir, const char *path, const char *data, u64 n, int mode)
{
	s64 fd = open_at(dir, path, O_WRONLY | O_CREAT | O_TRUNC, mode);
	if (fd < 0) return fd;
	write_all((int)fd, data, n);
	close_(fd);
	return 0;
}
static s64 write_file(const char *path, const char *data, u64 n) { return write_file_at(AT_FDCWD, path, data, n, 0644); }

// mkdir -p (the directories made have mode 0755 less the umask)
static s64 make_dirs(const char *path)
{
	STR(p, 4096);
	add(&p, path);
	if (p.too_long) return -36;
	for (u64 i = 1; i <= p.n; i++)
	{
		if (p.p[i] != '/' && p.p[i] != 0) continue;
		char c = p.p[i];
		p.p[i] = 0;
		s64 r = SYS3(SYS_mkdirat, AT_FDCWD, p.p, 0755);
		p.p[i] = c;
		if (r < 0 && r != -17) return r;
	}
	return is_dir(path) ? 0 : -20;
}

// Removes what is in a directory (rm -rf DIR/*, its dot files too), not the directory. The names of a batch are
// kept in the frame of its depth, and the directory is read again from its start until a pass removes nothing.
static void empty_dir(s64 dir)
{
	for (int removed = 1; removed;)
	{
		removed = 0;
		SYS3(62, dir, 0, 0); // lseek(dir, 0, SEEK_SET)
		char buf[2048], names[2048];
		s64 n;
		while ((n = SYS3(SYS_getdents64, dir, buf, sizeof buf)) > 0)
		{
			u64 used = 0;
			for (s64 at = 0; at < n;)
			{
				u16 reclen = *(u16 *)(buf + at + 16);
				const char *name = buf + at + 19;
				at += reclen;
				if (eq(name, ".") || eq(name, "..")) continue;
				u64 l = len(name) + 1;
				if (used + l > sizeof names) continue;
				memcpy(names + used, name, l);
				used += l;
			}
			for (u64 i = 0; i < used; i += len(names + i) + 1)
			{
				const char *name = names + i;
				s64 r = SYS3(SYS_unlinkat, dir, name, 0);
				if (r == -21)
				{
					s64 sub = open_at((int)dir, name, O_RDONLY | O_DIRECTORY | O_NOFOLLOW, 0);
					if (sub >= 0) { empty_dir(sub); close_(sub); }
					r = SYS3(SYS_unlinkat, dir, name, AT_REMOVEDIR);
				}
				if (r == 0) removed = 1;
			}
		}
	}
}

// The system's copy of a file into another (busybox for the agent's own use in the container's root)
static s64 copy_file(const char *from, const char *to, int mode)
{
	s64 in = open_(from, O_RDONLY, 0);
	if (in < 0) return in;
	s64 outfd = open_(to, O_WRONLY | O_CREAT | O_TRUNC, mode);
	if (outfd < 0) { close_(in); return outfd; }
	s64 r;
	while ((r = SYS4(SYS_sendfile, outfd, in, 0, 1 << 30)) > 0) {}
	close_(in);
	close_(outfd);
	return r < 0 ? r : 0;
}

// ---- mounts ----

static s64 mount_(const char *src, const char *dst, const char *type, u64 flags, const char *data)
{
	return SYS5(SYS_mount, src, dst, type, flags, data);
}

// mount -o: the options that are flags become flags, the others the file system's data (comma-separated)
static u64 mount_options(const char *opts, struct str *data)
{
	u64 flags = 0;
	STR(word, 256);
	for (const char *s = opts;; s++)
	{
		if (*s && *s != ',') { add_n(&word, s, 1); continue; }
		const char *w = word.p;
		static const struct { const char *name; u64 set, clear; } known[] = {
			{ "ro", MS_RDONLY, 0 }, { "rw", 0, MS_RDONLY }, { "nosuid", MS_NOSUID, 0 }, { "suid", 0, MS_NOSUID },
			{ "nodev", MS_NODEV, 0 }, { "dev", 0, MS_NODEV }, { "noexec", MS_NOEXEC, 0 }, { "exec", 0, MS_NOEXEC },
			{ "sync", MS_SYNCHRONOUS, 0 }, { "async", 0, MS_SYNCHRONOUS }, { "dirsync", MS_DIRSYNC, 0 },
			{ "noatime", MS_NOATIME, 0 }, { "atime", 0, MS_NOATIME }, { "nodiratime", MS_NODIRATIME, 0 },
			{ "diratime", 0, MS_NODIRATIME }, { "relatime", MS_RELATIME, 0 }, { "norelatime", 0, MS_RELATIME },
			{ "strictatime", MS_STRICTATIME, 0 }, { "lazytime", MS_LAZYTIME, 0 }, { "nolazytime", 0, MS_LAZYTIME },
			{ "defaults", 0, 0 },
		};
		int found = 0;
		for (u64 i = 0; i < sizeof known / sizeof known[0]; i++)
		{
			if (!eq(w, known[i].name)) continue;
			flags = (flags | known[i].set) & ~known[i].clear;
			found = 1;
			break;
		}
		if (!found && *w)
		{
			if (data->n) add(data, ",");
			add(data, w);
		}
		clear(&word);
		if (!*s) break;
	}
	return flags;
}

// ---- disks ----

#define BLKGETSIZE64 0x80081272UL
#define EXT4_IOC_RESIZE_FS 0x40086610UL

// The ext4 file system at DIR grown to its disk DEV, as the base's init grows a disk it mounts: a disk the host made
// larger, or one made of the template that was not grown. Nothing where it fills the disk already.
static void grow_fs(const char *dev, const char *dir)
{
	u64 size = 0;
	s64 d = open_(dev, O_RDONLY, 0);
	if (d < 0) return;
	s64 r = SYS3(SYS_ioctl, d, BLKGETSIZE64, &size);
	close_(d);
	s64 st[16] = { 0 }; // struct statfs: f_type, f_bsize, ...
	if (r < 0 || SYS2(SYS_statfs, dir, st) < 0 || st[0] != 0xEF53 || st[1] <= 0) return;
	u64 blocks = size / (u64)st[1];
	s64 f = open_(dir, O_RDONLY | O_DIRECTORY, 0);
	if (f < 0) return;
	SYS3(SYS_ioctl, f, EXT4_IOC_RESIZE_FS, &blocks);
	close_(f);
}

static void step_data(const char *dev)
{
	// The base's init, for a disk labelled kwdata: noatime, commit=1, discard if the device has it; the file system
	// grown to the disk; 1 s dirty expiry
	const char *name = starts(dev, "/dev/") ? dev + 5 : dev;
	STR(p, 256);
	add(&p, "/sys/class/block/"); add(&p, name); add(&p, "/queue/discard_max_bytes");
	char value[32];
	int discard = read_file(p.p, value, sizeof value) > 0 && value[0] >= '1' && value[0] <= '9';
	s64 r = mount_(dev, "/data", "ext4", MS_NOATIME, discard ? "commit=1,discard" : "commit=1");
	if (r < 0) fail_errno(10, "data: mount", dev, r);
	struct stat st;
	if (stat_at("/data", &st, 1) && (st.uid != 0 || st.gid != 0)) SYS5(SYS_fchownat, AT_FDCWD, "/data", 0, 0, 0);
	grow_fs(dev, "/data");
	write_file("/proc/sys/vm/dirty_expire_centisecs", "100\n", 4);
	write_file("/proc/sys/vm/dirty_writeback_centisecs", "100\n", 4);
}

static const char R[] = "/data/rootfs", K[] = "/run/kw-ctr";

static void step_volume(const char *dev, const char *n, const char *fresh)
{
	STR(v, 256);
	add(&v, K); add(&v, "/vol/"); add(&v, n);
	STR(what, 64);
	add(&what, "volume "); add(&what, n); add(&what, ": ");
	s64 r = make_dirs(v.p);
	if (r < 0) { add(&what, "mkdir"); fail_errno(11, what.p, v.p, r); }
	r = mount_(dev, v.p, "ext4", MS_NOATIME, 0);
	if (r < 0) { add(&what, "mount"); fail_errno(11, what.p, dev, r); }
	grow_fs(dev, v.p);
	if (eq(fresh, "1"))
	{
		s64 dir = open_(v.p, O_RDONLY | O_DIRECTORY, 0);
		if (dir >= 0) { empty_dir(dir); close_(dir); }
		add(&v, "/.kw-fresh");
		write_file(v.p, "", 0);
	}
}

// ip addr add ADDR/32 dev lo (rtnetlink); nothing where it cannot be
static void add_loopback_address(const char *addr)
{
	u8 a[4]; int part = 0; u32 value = 0; int digits = 0;
	for (const char *s = addr;; s++)
	{
		if (*s >= '0' && *s <= '9' && digits < 3) { value = value * 10 + (u32)(*s - '0'); digits++; continue; }
		if ((*s == '.' || !*s) && digits && value < 256 && part < 4) { a[part++] = (u8)value; value = 0; digits = 0; if (!*s) break; continue; }
		return;
	}
	if (part != 4) return;
	// The loopback's index
	s64 s = SYS3(SYS_socket, 2, 2 | O_CLOEXEC, 0); // AF_INET, SOCK_DGRAM
	if (s < 0) return;
	struct { char name[16]; int index; char pad[20]; } ifr = { "lo", 0, { 0 } };
	s64 r = SYS3(SYS_ioctl, s, 0x8933, &ifr); // SIOCGIFINDEX
	close_(s);
	if (r < 0) return;
	s = SYS3(SYS_socket, 16, 3 | O_CLOEXEC, 0); // AF_NETLINK, SOCK_RAW, NETLINK_ROUTE
	if (s < 0) return;
	struct __attribute__((packed))
	{
		u32 len; u16 type, flags; u32 seq, pid;           // nlmsghdr
		u8 family, prefixlen, ifa_flags, scope; u32 index; // ifaddrmsg
		u16 l1, t1; u8 local[4];                           // IFA_LOCAL
		u16 l2, t2; u8 address[4];                         // IFA_ADDRESS
	} m = { sizeof m, 20, 1 | 4 | 0x400 | 0x200, 1, 0, 2, 32, 0, 0, (u32)ifr.index, 8, 2, { 0 }, 8, 1, { 0 } };
	memcpy(m.local, a, 4);
	memcpy(m.address, a, 4);
	struct { u16 family, pad; u32 pid, groups; } kernel = { 16, 0, 0, 0 };
	if (sys6(SYS_sendto, (u64)s, (u64)&m, sizeof m, 0, (u64)&kernel, sizeof kernel) > 0)
	{
		char ack[256];
		SYS4(SYS_recvfrom, s, ack, sizeof ack, 0);
	}
	close_(s);
}

// ---- prepare ----

#define MAX_STEPS 64

struct prepare
{
	const char *data;
	struct { const char *dev, *n, *fresh; } volumes[16];
	int volume_count;
	const char *hostname, *address;
	int setup;
	const char *hosts[MAX_STEPS];
	int host_count;
	const char *mounts[MAX_STEPS];
	int mount_count;
	int root;
	const char *image;
	const char *layers_dev;
	const char *offsets[64];
	int offset_count;
};

// The fields of a line, split at tabs in place; the last field takes the rest of the line when `rest` is set
static int fields(char *line, char **f, int most, int rest)
{
	int n = 0;
	f[n++] = line;
	for (char *s = line; *s && n < most; s++)
	{
		if (*s != '\t') continue;
		*s = 0;
		f[n++] = s + 1;
		if (rest && n == most) break;
	}
	return n;
}

static void step_setup(struct prepare *p)
{
	s64 r = make_dirs(K);
	if (r >= 0) r = make_dirs(R);
	if (r < 0) fail_errno(12, "setup: mkdir", 0, r);
	STR(h, 512);
	add(&h, p->hostname); add(&h, "\n");
	if (write_file("/run/kw-ctr/hostname", h.p, h.n) < 0) fail(12, "setup: writing the hostname", 0);
	const char *a = *p->address ? p->address : "10.0.2.15";
	if (*p->address) add_loopback_address(p->address);
	STR(hosts, 1 << 16);
	add(&hosts, "127.0.0.1\tlocalhost\n::1\tlocalhost ip6-localhost ip6-loopback\n");
	add(&hosts, a); add(&hosts, "\t"); add(&hosts, p->hostname); add(&hosts, "\n");
	for (int i = 0; i < p->host_count; i++) { add(&hosts, p->hosts[i]); add(&hosts, "\n"); }
	if (hosts.too_long) fail(12, "setup: the hosts are too long", 0);
	if (write_file("/run/kw-ctr/hosts", hosts.p, hosts.n) < 0) fail(12, "setup: writing the hosts", 0);
	if (write_file("/run/kw-ctr/resolv.conf", "nameserver 10.0.2.3\n", 20) < 0) fail(12, "setup: writing resolv.conf", 0);
}

static void step_mounts(struct prepare *p)
{
	STR(m, 1 << 16);
	for (int i = 0; i < p->mount_count; i++) { add(&m, p->mounts[i]); add(&m, "\n"); }
	if (m.too_long) fail(13, "mounts: too many", 0);
	s64 r = make_dirs(K);
	if (r >= 0) r = write_file("/run/kw-ctr/mounts", m.p, m.n);
	if (r < 0) fail_errno(13, "mounts: writing", "/run/kw-ctr/mounts", r);
}

#define LOOP_CTL_GET_FREE 0x4C82
#define LOOP_CONFIGURE 0x4C0A

// A read-only loop device on DEV from OFFSET (losetup -r -o OFFSET); its path in `path`
static s64 loop_on(const char *dev, u64 offset, struct str *path)
{
	s64 ctl = open_("/dev/loop-control", O_RDWR, 0);
	if (ctl < 0) return ctl;
	s64 r = -16;
	for (int tries = 0; tries < 8 && r == -16; tries++)
	{
		s64 n = SYS2(SYS_ioctl, ctl, LOOP_CTL_GET_FREE);
		if (n < 0) { r = n; break; }
		clear(path);
		add(path, "/dev/loop"); add_number(path, (u64)n);
		s64 loop = open_(path->p, O_RDONLY, 0);
		if (loop < 0) { r = loop; break; }
		s64 backing = open_(dev, O_RDONLY, 0);
		if (backing < 0) { close_(loop); r = backing; break; }
		struct { u32 fd, block_size; u64 device, inode, rdevice, offset, sizelimit; u32 number, encrypt_type, key_size, flags; u8 names[160]; u64 init[2]; u64 reserved[8]; } config;
		memset(&config, 0, sizeof config);
		config.fd = (u32)backing;
		config.offset = offset;
		config.flags = 1; // LO_FLAGS_READ_ONLY
		r = SYS3(SYS_ioctl, loop, LOOP_CONFIGURE, &config);
		close_(backing);
		close_(loop);
	}
	close_(ctl);
	return r;
}

static s64 fsync_path(const char *path, int dir)
{
	s64 fd = open_(path, dir ? O_RDONLY | O_DIRECTORY : O_RDONLY, 0);
	if (fd < 0) return fd;
	s64 r = SYS1(SYS_fsync, fd);
	close_(fd);
	return r;
}

static void step_root(struct prepare *p)
{
	char image[256];
	if (read_file("/data/kw-image", image, sizeof image) > 0)
	{
		u64 n = len(image);
		while (n && (image[n - 1] == '\n' || image[n - 1] == '\r')) image[--n] = 0;
		if (eq(image, p->image)) { out(1, "kept\n"); return; }
	}
	int recorded = exists("/data/kw-layers");
	if (!p->layers_dev) { out(1, recorded ? "no-layers\n" : "unpack\n"); return; }
	STR(lower, 4096);
	STR(dir, 256);
	STR(loop, 64);
	for (int i = 0; i < p->offset_count; i++)
	{
		s64 offset = number(p->offsets[i]);
		if (offset < 0) fail(14, "root: a layer's offset is no number", p->offsets[i]);
		s64 r = loop_on(p->layers_dev, (u64)offset, &loop);
		if (r < 0)
		{
			STR(m, 64); add(&m, "root: no loop device for layer "); add_number(&m, (u64)i);
			fail(14, m.p, error_text(r));
		}
		clear(&dir);
		add(&dir, K); add(&dir, "/l/"); add_number(&dir, (u64)i);
		make_dirs(dir.p);
		r = mount_(loop.p, dir.p, "erofs", MS_RDONLY, 0);
		if (r < 0)
		{
			STR(m, 64); add(&m, "root: cannot mount layer "); add_number(&m, (u64)i);
			fail(14, m.p, error_text(r));
		}
		// (the lowest last: overlay's lowerdir lists the uppermost first)
		STR(before, 4096);
		add(&before, lower.p);
		clear(&lower);
		add(&lower, dir.p);
		if (before.n) { add(&lower, ":"); add(&lower, before.p); }
	}
	if (make_dirs("/data/upper") < 0 || make_dirs("/data/work") < 0 || make_dirs(R) < 0) fail(14, "root: mkdir", 0);
	STR(o, 4352);
	add(&o, "lowerdir="); add(&o, lower.p); add(&o, ",upperdir=/data/upper,workdir=/data/work,index=off");
	if (o.too_long) fail(14, "root: too many layers", 0);
	s64 r = mount_("overlay", R, "overlay", 0, o.p);
	if (r < 0) fail_errno(14, "root: mount overlay on", R, r);
	if (!recorded)
	{
		STR(count, 32);
		add_number(&count, (u64)p->offset_count); add(&count, "\n");
		write_file("/data/kw-layers", count.p, count.n);
		fsync_path("/data/kw-layers", 0);
		fsync_path("/data", 1);
	}
	out(1, recorded ? "kept\n" : "made\n");
}

static int prepare(void)
{
	// The steps: all of standard input, read before anything is done
	static char in[1 << 18];
	u64 n = 0;
	for (;;)
	{
		if (n + 1 >= sizeof in) fail(2, "prepare: the steps are too long", 0);
		s64 r = SYS3(SYS_read, 0, in + n, sizeof in - 1 - n);
		if (r <= 0) break;
		n += (u64)r;
	}
	in[n] = 0;
	static struct prepare p;
	for (char *line = in; *line;)
	{
		char *end = line;
		while (*end && *end != '\n') end++;
		char *next = *end ? end + 1 : end;
		*end = 0;
		char *f[72];
		if (starts(line, "host\t")) { if (p.host_count < MAX_STEPS) p.hosts[p.host_count++] = line + 5; }
		else if (starts(line, "mount\t")) { if (p.mount_count < MAX_STEPS) p.mounts[p.mount_count++] = line + 6; }
		else if (*line)
		{
			int c = fields(line, f, 72, 0);
			if (eq(f[0], "data") && c == 2) p.data = f[1];
			else if (eq(f[0], "volume") && c == 4 && p.volume_count < 16)
			{
				p.volumes[p.volume_count].dev = f[1]; p.volumes[p.volume_count].n = f[2]; p.volumes[p.volume_count].fresh = f[3];
				p.volume_count++;
			}
			else if (eq(f[0], "setup") && c >= 2) { p.setup = 1; p.hostname = f[1]; p.address = c > 2 ? f[2] : ""; }
			else if (eq(f[0], "root") && c >= 2)
			{
				p.root = 1; p.image = f[1];
				if (c > 2) { p.layers_dev = f[2]; for (int i = 3; i < c && p.offset_count < 64; i++) p.offsets[p.offset_count++] = f[i]; }
			}
			else fail(2, "prepare: an unknown step", f[0]);
		}
		line = next;
	}
	if (p.data) step_data(p.data);
	for (int i = 0; i < p.volume_count; i++) step_volume(p.volumes[i].dev, p.volumes[i].n, p.volumes[i].fresh);
	if (p.setup) step_setup(&p);
	if (p.mount_count || p.setup) step_mounts(&p);
	if (p.root) step_root(&p);
	return 0;
}

// ---- running a process in the container's root ----

static char *envp_[1];

static u64 umask_before;

// (busybox, for running it in the container: the copy-up of a new volume)
static s64 run_busybox(const char *const *argv)
{
	s64 pid = SYS2(SYS_clone, SIGCHLD, 0);
	if (pid == 0)
	{
		SYS3(SYS_execve, "/bin/busybox", argv, envp_);
		SYS1(SYS_exit_group, 127);
	}
	if (pid < 0) return pid;
	int status = 0;
	SYS4(SYS_wait4, pid, &status, 0, 0);
	return status;
}

// The process ends as its child ended: by the same signal, or with the same exit status
__attribute__((noreturn)) static void end_as(int status)
{
	int sig = status & 0x7f;
	if (sig)
	{
		u64 action[4] = { 0, 0, 0, 0 }; // SIG_DFL
		SYS4(SYS_rt_sigaction, sig, action, 0, 8);
		u64 set = 1UL << (sig - 1);
		SYS4(SYS_rt_sigprocmask, 1, &set, 0, 8); // SIG_UNBLOCK
		SYS2(SYS_kill, SYS1(SYS_getpid, 0), sig);
		SYS1(SYS_exit_group, 128 + sig);
	}
	SYS1(SYS_exit_group, (status >> 8) & 0xff);
	__builtin_unreachable();
}

// The user, as Docker looks it up: uid, gid, the home; failing as Docker does (exit 126)
struct user { u64 uid, gid; int set; char home[512]; };

static int lookup(const char *file, const char *key, int field, char *line_out, u64 cap)
{
	// The first line whose first field is `key`, or (`key` a number) whose field `field` (0-based) is
	static char content[1 << 17];
	if (read_file(file, content, sizeof content) < 0) return 0;
	int numeric = number(key) >= 0;
	for (char *line = content; *line;)
	{
		char *end = line;
		while (*end && *end != '\n') end++;
		char *next = *end ? end + 1 : end;
		*end = 0;
		char *f[8];
		u64 l = len(line);
		char copy[1024];
		if (l < sizeof copy)
		{
			memcpy(copy, line, l + 1);
			int c = 0;
			f[c++] = copy;
			for (char *s = copy; *s && c < 8; s++) if (*s == ':') { *s = 0; f[c++] = s + 1; }
			if (c > field && (eq(f[0], key) || (numeric && eq(f[field], key))))
			{
				if (l < cap) memcpy(line_out, line, l + 1);
				return 1;
			}
		}
		line = next;
	}
	return 0;
}

static void user_of(const char *spec, struct user *u)
{
	char name[256], group[256] = { 0 };
	u64 i = 0;
	const char *s = *spec ? spec : "0";
	for (; *s && *s != ':' && i + 1 < sizeof name; s++) name[i++] = *s;
	name[i] = 0;
	if (*s == ':') { u64 j = 0; for (s++; *s && j + 1 < sizeof group; s++) group[j++] = *s; group[j] = 0; }
	char line[1024];
	u->set = *spec != 0;
	u->home[0] = 0;
	if (lookup("/etc/passwd", name, 2, line, sizeof line))
	{
		char *f[8]; int c = 0; f[c++] = line;
		for (char *p = line; *p && c < 8; p++) if (*p == ':') { *p = 0; f[c++] = p + 1; }
		u->uid = (u64)number(c > 2 ? f[2] : "");
		u->gid = (u64)number(c > 3 ? f[3] : "");
		if (c > 5) { u64 l = len(f[5]); if (l < sizeof u->home) memcpy(u->home, f[5], l + 1); }
	}
	else
	{
		if (number(name) < 0)
		{
			STR(m, 512); add(&m, "unable to find user "); add(&m, name); add(&m, ": no matching entries in passwd file");
			fail(126, m.p, 0);
		}
		u->uid = (u64)number(name); u->gid = 0;
		u->home[0] = '/'; u->home[1] = 0;
	}
	if (*group)
	{
		if (lookup("/etc/group", group, 2, line, sizeof line))
		{
			char *f[8]; int c = 0; f[c++] = line;
			for (char *p = line; *p && c < 8; p++) if (*p == ':') { *p = 0; f[c++] = p + 1; }
			u->gid = (u64)number(c > 2 ? f[2] : "");
		}
		else if (number(group) >= 0) u->gid = (u64)number(group);
		else
		{
			STR(m, 512); add(&m, "unable to find group "); add(&m, group); add(&m, ": no matching entries in group file");
			fail(126, m.p, 0);
		}
	}
	if (!u->home[0]) { u->home[0] = '/'; u->home[1] = 0; }
}

// exec.sh's part, in the container's root: WORKDIR USER N ENV... -- COMMAND ARGS; it does not return
__attribute__((noreturn)) static void run_in_root(char **a)
{
	if (!a[0] || !a[1] || !a[2]) fail(125, "rulidot: EXEC is WORKDIR USER N ENV... -- COMMAND ARGS...", 0);
	const char *w = *a[0] ? a[0] : "/";
	s64 n = number(a[2]);
	if (n < 0) fail(125, "rulidot: N is no number", a[2]);
	char **env = a + 3;
	for (s64 i = 0; i < n; i++) if (!env[i]) fail(125, "rulidot: fewer environment variables than N", 0);
	char **cmd = env + n;
	if (*cmd && eq(*cmd, "--")) cmd++;
	struct user u;
	user_of(a[1], &u);

	// The working directory (made if missing, as Docker makes it)
	if (!is_dir(w)) make_dirs(w);
	if (SYS1(SYS_chdir, w) < 0)
	{
		STR(m, 4200); add(&m, "chdir to cwd (\""); add(&m, w); add(&m, "\") failed: no such directory");
		fail(126, m.p, 0);
	}

	// The command, by its path in the environment's PATH (empty components are the working directory)
	const char *path = "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin";
	int home = 0;
	for (s64 i = 0; i < n; i++)
	{
		if (starts(env[i], "PATH=")) path = env[i] + 5;
		if (starts(env[i], "HOME=")) home = 1;
	}
	if (!*cmd || !**cmd) fail(126, "no command specified", 0);
	STR(found, 4096);
	if (has(*cmd, '/')) add(&found, *cmd);
	else
	{
		const char *d = path;
		for (;;)
		{
			const char *e = d;
			while (*e && *e != ':') e++;
			clear(&found);
			if (e == d) add(&found, ".");
			else add_n(&found, d, (u64)(e - d));
			add(&found, "/"); add(&found, *cmd);
			struct stat st;
			if (!found.too_long && stat_at(found.p, &st, 1) && (st.mode & S_IFMT) == S_IFREG && SYS4(SYS_faccessat, AT_FDCWD, found.p, 1, 0) == 0) break;
			clear(&found);
			if (!*e) break;
			d = e + 1;
		}
		if (!found.n)
		{
			STR(m, 4200); add(&m, "exec: \""); add(&m, *cmd); add(&m, "\": executable file not found in $PATH");
			fail(127, m.p, 0);
		}
	}

	// The environment, exactly, and HOME if it has none
	static char *e[4096];
	s64 k = 0;
	for (s64 i = 0; i < n && k < 4094; i++) e[k++] = env[i];
	STR(h, 600);
	if (!home) { add(&h, "HOME="); add(&h, u.home); e[k++] = h.p; }
	e[k] = 0;

	// On a terminal, a session of its own with the terminal as its controlling one
	char termios[64];
	if (SYS3(SYS_ioctl, 0, 0x5401, termios) == 0) // TCGETS
	{
		SYS1(SYS_setsid, 0);
		SYS3(SYS_ioctl, 0, 0x540E, 1); // TIOCSCTTY
	}
	// The user, without supplementary groups
	if (u.set)
	{
		if (SYS2(SYS_setgroups, 0, 0) < 0 || SYS1(SYS_setgid, u.gid) < 0 || SYS1(SYS_setuid, u.uid) < 0)
			fail(126, "setting the user failed", 0);
	}
	SYS1(SYS_umask, umask_before);
	// (argv[0] is the command's path, as it was found)
	char *saved = *cmd;
	*cmd = found.p;
	s64 r = SYS3(SYS_execve, found.p, cmd, e);
	*cmd = saved;
	STR(m, 4200); add(&m, "exec: \""); add(&m, found.p); add(&m, "\"");
	fail(r == -2 ? 127 : 126, m.p, error_text(r));
}

// ---- start ----

static void mkdir_if_missing(const char *path) { if (!is_dir(path)) SYS3(SYS_mkdirat, AT_FDCWD, path, 0755); }
static void node(const char *path, u32 major, u32 minor)
{
	SYS4(SYS_mknodat, AT_FDCWD, path, S_IFCHR | 0666, (major << 8) | minor);
}

// The container's mounts (agent.sh's init: $K/mounts), in its root, which is the working directory
static void container_mounts(void)
{
	static char list[1 << 16];
	if (read_file("/run/kw-ctr/mounts", list, sizeof list) < 0) return;
	for (char *line = list; *line;)
	{
		char *end = line;
		while (*end && *end != '\n') end++;
		char *next = *end ? end + 1 : end;
		*end = 0;
		char *f[4];
		if (fields(line, f, 4, 1) == 4)
		{
			const char *type = f[0], *src = f[1], *dst = f[2], *opts = f[3];
			STR(t, 4096);
			add(&t, "."); add(&t, dst);
			if (t.too_long) fail(125, "a mount's target is too long", dst);
			if (eq(type, "tmpfs"))
			{
				STR(data, 1024);
				u64 flags = mount_options(opts, &data);
				s64 r = make_dirs(t.p);
				if (r >= 0) r = mount_("tmpfs", t.p, "tmpfs", flags, data.p);
				if (r < 0) { STR(m, 4200); add(&m, "cannot mount a tmpfs on "); add(&m, dst); fail(125, m.p, error_text(r)); }
			}
			else if (eq(type, "bind") || eq(type, "volume"))
			{
				if (is_dir(src)) make_dirs(t.p);
				else
				{
					STR(parent, 4096);
					add(&parent, t.p);
					u64 slash = parent.n;
					while (slash && parent.p[slash] != '/') slash--;
					parent.p[slash] = 0;
					make_dirs(parent.p);
					if (!exists(t.p)) write_file(t.p, "", 0);
				}
				STR(fresh, 4200);
				add(&fresh, src); add(&fresh, "/.kw-fresh");
				if (eq(type, "volume") && exists(fresh.p))
				{
					// A new volume first gets what the image has at its path (Docker's copy-up)
					SYS3(SYS_unlinkat, AT_FDCWD, fresh.p, 0);
					struct stat st;
					if (stat_at(t.p, &st, 1) && (st.mode & S_IFMT) == S_IFDIR)
					{
						STR(from, 4200); add(&from, t.p); add(&from, "/.");
						STR(to, 4200); add(&to, src); add(&to, "/");
						const char *argv[] = { "cp", "-a", from.p, to.p, 0 };
						run_busybox(argv);
						SYS5(SYS_fchownat, AT_FDCWD, src, st.uid, st.gid, 0);
						SYS4(SYS_fchmodat, AT_FDCWD, src, st.mode & 07777, 0);
					}
				}
				s64 r = mount_(src, t.p, 0, MS_BIND, 0);
				if (r < 0) { STR(m, 4200); add(&m, "cannot mount "); add(&m, dst); fail(125, m.p, error_text(r)); }
				STR(data, 1024);
				if (mount_options(opts, &data) & MS_RDONLY) mount_(0, t.p, 0, MS_REMOUNT | MS_BIND | MS_RDONLY, 0);
			}
		}
		line = next;
	}
}

// The container's root made the process's: what agent.sh's init did, in the namespaces made for it
static void enter_root(const char *hostname)
{
	umask_before = (u64)SYS1(SYS_umask, 0);
	mount_(0, "/", 0, MS_REC | MS_PRIVATE, 0);
	SYS2(SYS_sethostname, hostname, len(hostname));
	if (SYS1(SYS_chdir, R) < 0) fail(125, "the container's root is not there", R);
	mkdir_if_missing("proc"); mkdir_if_missing("sys"); mkdir_if_missing("dev"); mkdir_if_missing("tmp"); mkdir_if_missing("etc");
	mount_("proc", "proc", "proc", MS_NOSUID | MS_NODEV | MS_NOEXEC, 0);
	mount_("sysfs", "sys", "sysfs", MS_RDONLY | MS_NOSUID | MS_NODEV | MS_NOEXEC, 0);
	mount_("tmpfs", "dev", "tmpfs", MS_NOSUID, "mode=755,size=65536k");
	node("dev/null", 1, 3); node("dev/zero", 1, 5); node("dev/full", 1, 7);
	node("dev/random", 1, 8); node("dev/urandom", 1, 9); node("dev/tty", 5, 0);
	SYS3(SYS_mkdirat, AT_FDCWD, "dev/pts", 0755);
	SYS3(SYS_mkdirat, AT_FDCWD, "dev/shm", 0755);
	SYS3(SYS_mkdirat, AT_FDCWD, "dev/mqueue", 0755);
	// The machine's devpts (gid=5,mode=620,ptmxmode=666, as Docker mounts it): the machine is the container's, and the
	// terminals kwtty makes for the container's processes are there, so that ttyname() finds them
	if (mount_("/dev/pts", "dev/pts", 0, MS_BIND, 0) < 0)
		mount_("devpts", "dev/pts", "devpts", MS_NOSUID | MS_NOEXEC, "newinstance,ptmxmode=0666,mode=620,gid=5");
	SYS3(SYS_symlinkat, "pts/ptmx", AT_FDCWD, "dev/ptmx");
	mount_("shm", "dev/shm", "tmpfs", MS_NOSUID | MS_NODEV | MS_NOEXEC, "mode=1777,size=65536k");
	mount_("mqueue", "dev/mqueue", "mqueue", MS_NOSUID | MS_NODEV | MS_NOEXEC, 0);
	SYS3(SYS_symlinkat, "/proc/self/fd", AT_FDCWD, "dev/fd");
	SYS3(SYS_symlinkat, "/proc/self/fd/0", AT_FDCWD, "dev/stdin");
	SYS3(SYS_symlinkat, "/proc/self/fd/1", AT_FDCWD, "dev/stdout");
	SYS3(SYS_symlinkat, "/proc/self/fd/2", AT_FDCWD, "dev/stderr");
	// The base's busybox in the container's /dev/.kw, which the host runs there (docker cp, top; it is static)
	SYS3(SYS_mkdirat, AT_FDCWD, "dev/.kw", 0755);
	copy_file("/bin/busybox", "dev/.kw/busybox", 0755);
	static const char *const files[] = { "hosts", "hostname", "resolv.conf" };
	for (int i = 0; i < 3; i++)
	{
		STR(to, 64); add(&to, "etc/"); add(&to, files[i]);
		STR(from, 64); add(&from, K); add(&from, "/"); add(&from, files[i]);
		struct stat st;
		if (stat_at(to.p, &st, 0) && (st.mode & S_IFMT) == S_IFLNK) SYS3(SYS_unlinkat, AT_FDCWD, to.p, 0);
		if (!lexists(to.p)) write_file(to.p, "", 0);
		mount_(from.p, to.p, 0, MS_BIND, 0);
	}
	container_mounts();
	u64 limit[2] = { 1048576, 1048576 };
	if (SYS4(SYS_prlimit64, 0, 7, limit, 0) < 0) { limit[0] = limit[1] = 524288; SYS4(SYS_prlimit64, 0, 7, limit, 0); }
	mount_(R, R, 0, MS_BIND | MS_REC, 0);
	if (SYS1(SYS_chdir, R) < 0 || mount_(".", "/", 0, MS_MOVE, 0) < 0 || SYS1(SYS_chroot, ".") < 0)
		fail(125, "moving the container's root failed", 0);
}

// The host's port for what start tells it (Sandbox.AgentPort)
#define HOST_PORT 1021

// A line to the host; one that is gone is no reason to end otherwise than the container did (MSG_NOSIGNAL)
static void tell_host(s64 host, const char *line)
{
	u64 n = len(line);
	while (n)
	{
		s64 w = sys6(SYS_sendto, (u64)host, (u64)line, n, 0x4000, 0, 0);
		if (w == -4) continue;
		if (w <= 0) return;
		line += w; n -= (u64)w;
	}
}

static int start(char **argv)
{
	if (!argv[0]) fail(2, "usage: rulidoc start HOSTNAME EXEC...", 0);
	// The host hears when the container's command runs (docker start returns then) and that the disks were synced
	// at the end, which spares it a process of its own for each (the child has the socket until its exec)
	s64 host = SYS3(SYS_socket, 40, 1 | O_CLOEXEC, 0); // AF_VSOCK, SOCK_STREAM
	struct { u16 family, reserved; u32 port, cid; u8 flags, zero[3]; } to = { 40, 0, HOST_PORT, 2, 0, { 0, 0, 0 } }; // CID 2: the host
	s64 r = host < 0 ? host : SYS3(SYS_connect, host, &to, sizeof to);
	if (r < 0) fail_errno(125, "cannot reach the host on vsock", 0, r);
	if (SYS1(SYS_unshare, CLONE_NEWNS | CLONE_NEWUTS | CLONE_NEWIPC | CLONE_NEWPID) < 0) fail(125, "unshare failed", 0);
	// The child knows when the container's command runs (its end of the pipe goes at its exec) or it has ended
	int ready[2];
	if (SYS2(SYS_pipe2, ready, O_CLOEXEC) < 0) fail(125, "pipe failed", 0);
	s64 pid = SYS2(SYS_clone, SIGCHLD, 0);
	if (pid < 0) fail(125, "fork failed", 0);
	if (pid == 0)
	{
		close_(ready[0]);
		enter_root(argv[0]);
		run_in_root(argv + 1);
	}
	close_(ready[1]);
	char b;
	while (SYS3(SYS_read, ready[0], &b, 1) > 0) {}
	close_(ready[0]);
	STR(init, 32); add(&init, "init "); add_number(&init, (u64)pid); add(&init, "\n");
	tell_host(host, init.p);
	int status = 0;
	while (SYS4(SYS_wait4, pid, &status, 0, 0) == -4) {}
	// Every process of the container has ended with its init (its PID namespace's), which the host takes as the
	// container's end (a stop has nothing left to signal); what they wrote is flushed before the host takes the
	// machine apart
	tell_host(host, "ended\n");
	SYS1(SYS_sync, 0);
	tell_host(host, "synced\n");
	end_as(status);
}

// ---- exec ----

static int exec_in(char **argv)
{
	if (!argv[0] || number(argv[0]) <= 0) fail(125, "usage: rulidoc exec PID EXEC...", 0);
	static const char *const kinds[] = { "ipc", "uts", "pid", "mnt" };
	s64 ns[4];
	STR(p, 64);
	for (int i = 0; i < 4; i++)
	{
		clear(&p); add(&p, "/proc/"); add(&p, argv[0]); add(&p, "/ns/"); add(&p, kinds[i]);
		ns[i] = open_(p.p, O_RDONLY, 0);
		if (ns[i] < 0) fail_errno(125, "the container is not running:", p.p, ns[i]);
	}
	clear(&p); add(&p, "/proc/"); add(&p, argv[0]); add(&p, "/root");
	s64 root = open_(p.p, O_RDONLY | O_DIRECTORY, 0);
	if (root < 0) fail_errno(125, "the container is not running:", p.p, root);
	for (int i = 0; i < 4; i++)
	{
		if (SYS2(SYS_setns, ns[i], 0) < 0) fail(125, "setns failed", kinds[i]);
		close_(ns[i]);
	}
	if (SYS1(SYS_fchdir, root) < 0 || SYS1(SYS_chroot, ".") < 0) fail(125, "entering the container's root failed", 0);
	close_(root);
	umask_before = (u64)SYS1(SYS_umask, 022);
	SYS1(SYS_umask, umask_before); // (only read: run_in_root sets it again before the exec)
	// (the PID namespace is the children's)
	s64 pid = SYS2(SYS_clone, SIGCHLD, 0);
	if (pid < 0) fail(125, "fork failed", 0);
	if (pid == 0) run_in_root(argv + 1);
	int status = 0;
	while (SYS4(SYS_wait4, pid, &status, 0, 0) == -4) {}
	end_as(status);
}

// ---- signal ----

static int signal_(char **argv)
{
	if (!argv[0] || !argv[1] || number(argv[1]) <= 0) fail(2, "usage: rulidoc signal SIGNAL PID", 0);
	static const char *const names[] = { 0, "HUP", "INT", "QUIT", "ILL", "TRAP", "ABRT", "BUS", "FPE", "KILL", "USR1", "SEGV",
		"USR2", "PIPE", "ALRM", "TERM", "STKFLT", "CHLD", "CONT", "STOP", "TSTP", "TTIN", "TTOU", "URG", "XCPU", "XFSZ",
		"VTALRM", "PROF", "WINCH", "IO", "PWR", "SYS" };
	const char *s = argv[0];
	if (starts(s, "SIG")) s += 3;
	s64 sig = number(s);
	for (int i = 1; sig < 0 && i < 32; i++) if (eq(s, names[i])) sig = i;
	if (sig < 0 && eq(s, "IOT")) sig = 6;
	if (sig < 0 && eq(s, "CLD")) sig = 17;
	if (sig < 0 && eq(s, "POLL")) sig = 29;
	if (sig < 0 || sig > 64) fail(1, "kill: bad signal name", argv[0]);
	s64 r = SYS2(SYS_kill, number(argv[1]), sig);
	// (ESRCH: it has ended, and the start that waited for it ends after it: no error, but the host is told so)
	if (r == -3) return 3;
	if (r < 0) fail_errno(1, "kill:", argv[1], r);
	return 0;
}

// ---- serve: the agent kept running, on kwtty's frames ----
//
// A machine resumed from a sandbox template has the agent there already, listening: the host asks it, not kwtty, for
// what it runs in the machine, and the agent runs its own commands in a child of the session, without the exec of
// itself (and kwtty's fork and exec of it) that a machine resumed from the template would otherwise do twice before
// the container's command runs, all of it code that the guest's CPU has not translated yet after the resume.
//
// The frames are kwtty's: u8 type, u8 flags, u16 length (little-endian), the payload. The host sends OPEN (u16
// version; u16 rows, cols, xpixel, ypixel, zero for pipes; then options of u8 tag, bit 7 critical, u16 length and the
// value: 1 TERM, 2 ENV, 3 ARG, 4 CWD, 5 PIPES, 7 USER), then DATA (to stdin), EOF, RESIZE (u16 rows, cols, xpixel,
// ypixel) and SIGNAL (the name); the agent answers OPENED (u16 version, u32 features, u32 pid, u32 pts) or ERROR, then
// DATA (stdout, or the terminal), STDERR and EXIT (u8 how: 0 exited, 1 by a signal; u8 the status or the signal; u8 a
// core was dumped). It is root, and runs as root alone; CONNECT (6), a raw stream to a port of the guest's, is kwtty's.

#define SYS_fcntl 25
#define SYS_signalfd4 74
#define SYS_bind 200
#define SYS_listen 201
#define SYS_accept4 242
#define SERVE_PORT 1024
#define O_NOCTTY 0400
#define O_NONBLOCK 04000
#define F_GETFL 3
#define F_SETFL 4
#define POLLIN 1
#define POLLOUT 4
#define POLLHUP 0x10
#define TIOCSCTTY 0x540E
#define TIOCSWINSZ 0x5414
#define TIOCGPTN 0x80045430
#define TIOCSPTLCK 0x40045431
#define F_OPEN 1
#define F_OPENED 1
#define F_DATA 2
#define F_RESIZE 3
#define F_EXIT 4
#define F_ERROR 5
#define F_SIGNAL 6
#define F_EOF 7
#define F_STDERR 8
#define O_TERM 1
#define O_ENV 2
#define O_ARG 3
#define O_CWD 4
#define O_PIPES 5
#define O_USER 7
#define FEATURE_PIPES 1

struct pollfd { int fd; short events, revents; };

int main(int argc, char **argv, char **envp);

static int read_full(s64 fd, void *into, u64 n)
{
	u8 *p = into;
	while (n)
	{
		s64 r = SYS3(SYS_read, fd, p, n);
		if (r == -4) continue;
		if (r <= 0) return 0;
		p += r; n -= (u64)r;
	}
	return 1;
}

// (to the host's connection: no SIGPIPE when it has gone)
static void send_all(s64 fd, const void *data, u64 n)
{
	const u8 *p = data;
	while (n)
	{
		s64 w = sys6(SYS_sendto, (u64)fd, (u64)p, n, 0x4000, 0, 0); // MSG_NOSIGNAL
		if (w == -4) continue;
		if (w <= 0) return;
		p += w; n -= (u64)w;
	}
}

static void send_frame(s64 fd, int type, const void *payload, u64 n)
{
	u8 head[4] = { (u8)type, 0, (u8)n, (u8)(n >> 8) };
	send_all(fd, head, 4);
	if (n) send_all(fd, payload, n);
}

static void send_error(s64 fd, const char *text) { send_frame(fd, F_ERROR, text, len(text)); }

static void nonblocking(s64 fd) { SYS3(SYS_fcntl, fd, F_SETFL, SYS2(SYS_fcntl, fd, F_GETFL) | O_NONBLOCK); }

static int signal_number(const char *s)
{
	static const char *const names[] = { 0, "HUP", "INT", "QUIT", "ILL", "TRAP", "ABRT", "BUS", "FPE", "KILL", "USR1", "SEGV",
		"USR2", "PIPE", "ALRM", "TERM", "STKFLT", "CHLD", "CONT", "STOP", "TSTP", "TTIN", "TTOU", "URG", "XCPU", "XFSZ",
		"VTALRM", "PROF", "WINCH", "IO", "PWR", "SYS" };
	for (int i = 1; i < 32; i++) if (eq(s, names[i])) return i;
	return 0;
}

static int ends_with(const char *s, const char *suffix)
{
	u64 a = len(s), b = len(suffix);
	return a >= b && eq(s + a - b, suffix);
}

// A session: OPEN, the program in a child on pipes or on a terminal, what it writes as DATA and STDERR, what the host
// sends to its stdin, its terminal's size and signals, and its EXIT
static int session(s64 conn)
{
	static u8 open[65536];
	static char strings[65536 + 1024];
	static char *argv[256], *envp[257];
	static char term_env[80];
	u8 head[4];
	if (!read_full(conn, head, 4) || head[0] != F_OPEN) return 1;
	u64 n = head[2] | (u64)head[3] << 8;
	if (n < 10 || !read_full(conn, open, n)) return 1;
	int argc = 0, envc = 0, pipes = 0;
	const char *cwd = 0, *term = 0;
	u64 used = 0;
	for (u64 at = 10; at + 3 <= n;)
	{
		int tag = open[at] & 0x7f, critical = open[at] & 0x80;
		u64 l = open[at + 1] | (u64)open[at + 2] << 8;
		at += 3;
		if (at + l > n) return 1;
		char *v = strings + used;
		memcpy(v, open + at, l);
		v[l] = 0;
		used += l + 1;
		at += l;
		if (tag == O_ARG) { if (argc < 255) argv[argc++] = v; }
		else if (tag == O_ENV) { if (envc < 255) envp[envc++] = v; }
		else if (tag == O_CWD) cwd = v;
		else if (tag == O_PIPES) pipes = 1;
		else if (tag == O_TERM) term = v;
		else if (tag == O_USER)
		{
			if (*v && !eq(v, "root") && !eq(v, "0")) { send_error(conn, "rulidoc serve: it runs programs as root alone"); return 1; }
		}
		else if (critical) { send_error(conn, "rulidoc serve: an option it does not know"); return 1; }
	}
	argv[argc] = 0;
	u16 rows = (u16)(open[2] | open[3] << 8), cols = (u16)(open[4] | open[5] << 8);
	int terminal = !pipes;
	if (argc == 0 || (terminal && (!rows || !cols))) { send_error(conn, "rulidoc serve: no program, or neither pipes nor a terminal"); return 1; }
	if (terminal && term && len(term) < 64)
	{
		STR(t, 80);
		add(&t, "TERM="); add(&t, term);
		memcpy(term_env, t.p, t.n + 1);
		envp[envc++] = term_env;
	}
	envp[envc] = 0;

	// The program's ends: pipes (stdin, stdout, stderr), or a terminal's other end
	int in[2] = { -1, -1 }, outp[2] = { -1, -1 }, errp[2] = { -1, -1 };
	s64 master = -1;
	u32 pts = 0;
	STR(slave, 32);
	if (terminal)
	{
		master = open_("/dev/ptmx", O_RDWR | O_NOCTTY, 0);
		int unlock = 0;
		if (master < 0 || SYS3(SYS_ioctl, master, TIOCSPTLCK, &unlock) < 0 || SYS3(SYS_ioctl, master, TIOCGPTN, &pts) < 0)
		{
			send_error(conn, "rulidoc serve: no terminal to be had");
			return 1;
		}
		u16 size[4] = { rows, cols, (u16)(open[6] | open[7] << 8), (u16)(open[8] | open[9] << 8) };
		SYS3(SYS_ioctl, master, TIOCSWINSZ, size);
		add(&slave, "/dev/pts/"); add_number(&slave, pts);
	}
	else if (SYS2(SYS_pipe2, in, O_CLOEXEC) < 0 || SYS2(SYS_pipe2, outp, O_CLOEXEC) < 0 || SYS2(SYS_pipe2, errp, O_CLOEXEC) < 0)
	{
		send_error(conn, "rulidoc serve: no pipes to be had");
		return 1;
	}
	// The child's end, on a descriptor that the poll wakes for
	u64 chld = 1UL << (SIGCHLD - 1);
	SYS4(SYS_rt_sigprocmask, 0, &chld, 0, 8); // SIG_BLOCK
	s64 sfd = SYS4(SYS_signalfd4, -1, &chld, 8, O_CLOEXEC | O_NONBLOCK);
	s64 pid = SYS2(SYS_clone, SIGCHLD, 0);
	if (pid < 0) { send_error(conn, "rulidoc serve: fork failed"); return 1; }
	if (pid == 0)
	{
		SYS4(SYS_rt_sigprocmask, 1, &chld, 0, 8); // SIG_UNBLOCK
		close_(conn); close_(sfd);
		if (terminal)
		{
			// A session of its own, with the terminal as its controlling one
			SYS1(SYS_setsid, 0);
			s64 t = open_(slave.p, O_RDWR, 0);
			if (t < 0) SYS1(SYS_exit_group, 126);
			SYS3(SYS_ioctl, t, TIOCSCTTY, 0);
			SYS3(SYS_dup3, t, 0, 0); SYS3(SYS_dup3, t, 1, 0); SYS3(SYS_dup3, t, 2, 0);
			close_(t); close_(master);
		}
		else
		{
			SYS3(SYS_dup3, in[0], 0, 0); SYS3(SYS_dup3, outp[1], 1, 0); SYS3(SYS_dup3, errp[1], 2, 0);
			close_(in[0]); close_(in[1]); close_(outp[0]); close_(outp[1]); close_(errp[0]); close_(errp[1]);
		}
		if (cwd && SYS1(SYS_chdir, cwd) < 0) fail(126, "cannot enter", cwd);
		// rulidoc's own commands without an exec: the server has them in it already
		if (argc >= 2 && ends_with(argv[0], "/rulidoc") && !eq(argv[1], "serve")) SYS1(SYS_exit_group, main(argc, argv, envp));
		s64 e = SYS3(SYS_execve, argv[0], argv, envp);
		fail_errno(127, "cannot run", argv[0], e);
	}
	// (a program that has closed its stdin: what is written to it is dropped, and this process goes on)
	u64 ignore[4] = { 1, 0, 0, 0 }; // SIG_IGN
	SYS4(SYS_rt_sigaction, 13, ignore, 0, 8); // SIGPIPE
	s64 input = terminal ? master : in[1], output = terminal ? master : outp[0], errors = terminal ? -1 : errp[0];
	if (!terminal) { close_(in[0]); close_(outp[1]); close_(errp[1]); }
	nonblocking(input);
	if (output != input) nonblocking(output);
	if (errors >= 0) nonblocking(errors);
	// OPENED: u16 version, u32 features, u32 pid, u32 pts
	u8 opened[14] = { 1, 0, FEATURE_PIPES, 0, 0, 0, (u8)pid, (u8)(pid >> 8), (u8)(pid >> 16), (u8)(pid >> 24),
		(u8)pts, (u8)(pts >> 8), (u8)(pts >> 16), (u8)(pts >> 24) };
	send_frame(conn, F_OPENED, opened, sizeof opened);

	// What the host sends for stdin waits here until the program takes it: the host is not read while much waits, and
	// neither side waits for the other to read
	static u8 pending[1 << 18];
	static u8 frame[65536];
	static u8 buf[16384];
	u64 from = 0, to = 0;
	int conn_open = 1, out_open = 1, err_open = errors >= 0, ended = 0, eof = 0, status = 0;
	for (;;)
	{
		if (ended && !out_open && !err_open) break;
		int waiting = to > from && input >= 0;
		struct pollfd fds[5] = {
			{ conn_open && to - from + sizeof frame <= sizeof pending ? (int)conn : -1, POLLIN, 0 },
			{ out_open ? (int)output : -1, POLLIN, 0 },
			{ err_open ? (int)errors : -1, POLLIN, 0 },
			{ (int)sfd, POLLIN, 0 },
			{ waiting && input != output ? (int)input : -1, POLLOUT, 0 } };
		if (waiting && input == output && out_open) fds[1].events |= POLLOUT;
		// (once the program has ended, what is left of its output is taken without waiting for others that hold its ends)
		struct { s64 sec, nsec; } now = { 0, 0 };
		s64 r = SYS5(SYS_ppoll, fds, 5, ended ? &now : 0, 0, 8);
		if (r == -4) continue;
		if (r < 0 || (r == 0 && ended)) break;
		if (fds[3].revents & POLLIN)
		{
			u8 info[128];
			while (SYS3(SYS_read, sfd, info, sizeof info) > 0) {}
			if (SYS4(SYS_wait4, pid, &status, 1, 0) == pid) ended = 1; // WNOHANG
		}
		if ((fds[4].revents | fds[1].revents) & POLLOUT && to > from)
		{
			s64 w = SYS3(SYS_write, input, pending + from, to - from);
			if (w > 0) from += (u64)w;
			else if (w != -11 && w != -4) from = to; // (its stdin is gone: dropped)
			if (from == to) from = to = 0;
		}
		if (fds[1].revents & (POLLIN | POLLHUP))
		{
			s64 got = SYS3(SYS_read, output, buf, sizeof buf);
			if (got > 0) send_frame(conn, F_DATA, buf, (u64)got);
			else if (got != -11 && got != -4) { out_open = 0; if (output != input) close_(output); } // (a terminal: EIO once its other end is closed)
		}
		if (fds[2].revents & (POLLIN | POLLHUP))
		{
			s64 got = SYS3(SYS_read, errors, buf, sizeof buf);
			if (got > 0) send_frame(conn, F_STDERR, buf, (u64)got);
			else if (got != -11 && got != -4) { err_open = 0; close_(errors); }
		}
		if (fds[0].revents & (POLLIN | POLLHUP))
		{
			u8 h[4];
			u64 m = 0;
			if (!read_full(conn, h, 4) || !read_full(conn, frame, m = h[2] | (u64)h[3] << 8))
			{
				// The host has gone: so does the program
				conn_open = 0;
				if (!ended) SYS2(SYS_kill, pid, 9);
				continue;
			}
			if (h[0] == F_DATA && input >= 0 && !eof)
			{
				if (to + m > sizeof pending) { memmove(pending, pending + from, to - from); to -= from; from = 0; }
				memcpy(pending + to, frame, m);
				to += m;
			}
			else if (h[0] == F_EOF && !terminal) eof = 1; // (a terminal has no end of its input: Ctrl-D is the program's to read)
			else if (h[0] == F_RESIZE && terminal && m >= 8) SYS3(SYS_ioctl, master, TIOCSWINSZ, frame);
			else if (h[0] == F_SIGNAL && m < 16)
			{
				char name[16];
				memcpy(name, frame, m);
				name[m] = 0;
				int sig = signal_number(name);
				if (sig && !ended) SYS2(SYS_kill, pid, sig);
			}
		}
		// The end of the host's input, once the program has the rest of it: before the next poll, which a program that
		// reads to the end and writes nothing until then would never wake
		if (eof && from == to && input >= 0) { close_(input); input = -1; }
	}
	if (!ended) while (SYS4(SYS_wait4, pid, &status, 0, 0) == -4) {}
	int sig = status & 0x7f;
	u8 exit[3] = { (u8)(sig ? 1 : 0), (u8)(sig ? sig : (status >> 8) & 0xff), (u8)((status & 0x80) ? 1 : 0) };
	if (conn_open) send_frame(conn, F_EXIT, exit, sizeof exit);
	return 0;
}

static int serve(char **argv)
{
	u32 port = argv[0] && number(argv[0]) > 0 ? (u32)number(argv[0]) : SERVE_PORT;
	s64 s = SYS3(SYS_socket, 40, 1 | O_CLOEXEC, 0); // AF_VSOCK, SOCK_STREAM
	struct { u16 family, reserved; u32 port, cid; u8 flags, zero[3]; } at = { 40, 0, port, 0xFFFFFFFF, 0, { 0, 0, 0 } }; // any CID
	if (s < 0 || SYS3(SYS_bind, s, &at, sizeof at) < 0 || SYS2(SYS_listen, s, 16) < 0) fail(1, "serve: cannot listen on vsock", 0);
	// It returns once it listens: the host's next connection is taken
	s64 pid = SYS2(SYS_clone, SIGCHLD, 0);
	if (pid < 0) fail(1, "serve: fork failed", 0);
	if (pid > 0) return 0;
	SYS1(SYS_setsid, 0);
	s64 null = open_("/dev/null", O_RDWR, 0);
	if (null >= 0) { SYS3(SYS_dup3, null, 0, 0); SYS3(SYS_dup3, null, 1, 0); SYS3(SYS_dup3, null, 2, 0); close_(null); }
	// (the sessions are not waited for: they are reaped as they end)
	u64 ignore[4] = { 1, 0, 0, 0 }; // SIG_IGN
	SYS4(SYS_rt_sigaction, SIGCHLD, ignore, 0, 8);
	for (;;)
	{
		// The host's connections alone (CID 2): a process of the guest's, a container's among them, is refused, as
		// what the agent runs, it runs as root outside the containers' namespaces
		struct { u16 family, reserved; u32 port, cid; u8 flags, zero[3]; } peer;
		u32 size = sizeof peer;
		s64 c = SYS4(SYS_accept4, s, &peer, &size, O_CLOEXEC);
		if (c < 0) continue;
		if (peer.cid != 2) { close_(c); continue; }
		s64 child = SYS2(SYS_clone, SIGCHLD, 0);
		if (child == 0)
		{
			close_(s);
			u64 standard[4] = { 0, 0, 0, 0 }; // SIG_DFL: the session waits for its program
			SYS4(SYS_rt_sigaction, SIGCHLD, standard, 0, 8);
			SYS1(SYS_exit_group, session(c));
		}
		close_(c);
	}
}

int main(int argc, char **argv, char **envp)
{
	(void)envp;
	if (argc < 2) fail(2, "usage: rulidoc prepare|start|exec|signal|version|serve ...", 0);
	const char *command = argv[1];
	if (eq(command, "prepare")) return prepare();
	if (eq(command, "start")) return start(argv + 2);
	if (eq(command, "exec")) return exec_in(argv + 2);
	if (eq(command, "signal")) return signal_(argv + 2);
	if (eq(command, "version")) { out(1, source_id); out(1, "\n"); return 0; }
	if (eq(command, "serve")) return serve(argv + 2);
	fail(2, "rulidoc: an unknown command", command);
}

__attribute__((naked, noreturn)) void _start(void)
{
	__asm__ volatile(
		"ldr x0, [sp]\n"
		"add x1, sp, #8\n"
		"add x2, x1, x0, lsl #3\n"
		"add x2, x2, #8\n"
		"bl main\n"
		"mov x8, #94\n"
		"svc #0\n");
}

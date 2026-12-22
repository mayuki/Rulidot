// SPDX-License-Identifier: GPL-2.0-or-later
// Boot helpers for kwbox based on unkernel's guest/base/initramfs/init
// and guest/base/rootfs/usr/lib/kw/rc, Copyright (C) 2026 Pooya Parsa.
#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <stdio.h>
#include <string.h>
#include <sys/mount.h>
#include <sys/stat.h>
#include <unistd.h>

#define RESTRICTED (MS_NOSUID | MS_NODEV | MS_NOEXEC)

/* Keep going on a failed mount, as the shell does. */
static void mount_fs(const char *type, const char *dir, unsigned long flags, const char *data)
{
	if (mount(type, dir, type, flags, data) < 0)
		perror(dir);
}

static void early(void)
{
	mount_fs("devtmpfs", "/dev", 0, NULL);
	mount_fs("proc", "/proc", RESTRICTED, NULL);
	mount_fs("sysfs", "/sys", RESTRICTED, NULL);
	mount_fs("tmpfs", "/run", MS_NOSUID | MS_NODEV, "mode=755");
}

static void directory(const char *path, mode_t mode)
{
	if (mkdir(path, mode) == 0) {
		/* mkdir -m 1777 must override the inherited umask. */
		if (mode == 01777 && chmod(path, mode) < 0)
			perror(path);
	} else if (errno != EEXIST) {
		perror(path);
	}
}

/* As with mountpoint, compare each of these non-root paths to its parent. */
static void mount_once(const char *type, const char *path, const char *parent,
                       unsigned long flags, const char *data)
{
	struct stat st, up;
	if (stat(path, &st) == 0 && stat(parent, &up) == 0 && st.st_dev != up.st_dev)
		return;
	mount_fs(type, path, flags, data);
}

static void link_fd(const char *target, const char *path)
{
	if (symlink(target, path) < 0 && errno != EEXIST)
		perror(path);
}

static void devices(void)
{
	mount_once("cgroup2", "/sys/fs/cgroup", "/sys/fs", RESTRICTED, NULL);
	directory("/dev/pts", 0777);
	directory("/dev/shm", 0777);
	mount_once("devpts", "/dev/pts", "/dev", 0, "gid=5,mode=620,ptmxmode=666");
	mount_once("tmpfs", "/dev/shm", "/dev", MS_NOSUID | MS_NODEV, "mode=1777");
	link_fd("/proc/self/fd", "/dev/fd");
	link_fd("/proc/self/fd/0", "/dev/stdin");
	link_fd("/proc/self/fd/1", "/dev/stdout");
	link_fd("/proc/self/fd/2", "/dev/stderr");
	directory("/run/lock", 01777);

	char name[256] = "";
	FILE *file = fopen("/etc/hostname", "r");
	if (file) {
		if (fgets(name, sizeof(name), file))
			name[strcspn(name, "\n")] = 0;
		fclose(file);
	}
	if (!*name || !strcmp(name, "localhost") || !strncmp(name, "localhost.", 10))
		strcpy(name, "unkernel");
	if (sethostname(name, strlen(name)) < 0)
		perror("hostname");
}

/* Both 16-byte labels are in the same sector. Match the original dd | tr -d '\0'
 * probes, including the order of devices and the preference for ext4. */
static int matches(const unsigned char *label, const char *wanted)
{
	for (int i = 0; i < 16; i++)
		if (label[i] && label[i] != *wanted++)
			return 0;
	return !*wanted;
}

static void volumes(int count, char **paths)
{
	const char *wanted[] = { "kwdata", "kwroot" };
	for (int i = 0; i < count && (wanted[0] || wanted[1]); i++) {
		const char *name = strrchr(paths[i], '/');
		char dev[256];
		if (!name || strncmp(name, "/wd", 3) ||
		    snprintf(dev, sizeof(dev), "/dev%s", name) >= (int)sizeof(dev))
			continue;
		int fd = open(dev, O_RDONLY | O_CLOEXEC);
		if (fd < 0)
			continue;
		unsigned char sb[136];
		ssize_t n = pread(fd, sb, sizeof(sb), 1024);
		close(fd);
		for (int j = 0; j < 2; j++) {
			if (!wanted[j])
				continue;
			const char *type = NULL;
			if (n >= 136 && matches(sb + 120, wanted[j]))
				type = "ext4";
			else if (n >= 80 && matches(sb + 64, wanted[j]))
				type = "erofs";
			if (type) {
				printf("%s:%s:%s\n", wanted[j], type, dev);
				wanted[j] = NULL;
			}
		}
	}
}

int kwinit_main(int argc, char **argv)
{
	if (argc == 2 && !strcmp(argv[1], "early"))
		early();
	else if (argc == 2 && !strcmp(argv[1], "devices"))
		devices();
	else if (argc >= 2 && !strcmp(argv[1], "volumes"))
		volumes(argc - 2, argv + 2);
	else
		return 2;
	return 0;
}

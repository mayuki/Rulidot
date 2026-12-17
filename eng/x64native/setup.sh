# In the guest, as root: the loader where binfmt_misc finds it, its registration, and BusyBox of x86_64 in /opt/x64/bin
cp /x64/x64-loader /usr/local/bin/x64-loader
mountpoint -q /proc/sys/fs/binfmt_misc || mount -t binfmt_misc none /proc/sys/fs/binfmt_misc
[ -e /proc/sys/fs/binfmt_misc/x86-64 ] || echo ':x86-64:M::\x7fELF\x02\x01\x01\x00\x00\x00\x00\x00\x00\x00\x00\x00\x02\x00\x3e\x00:\xff\xff\xff\xff\xff\xfe\xfe\x00\xff\xff\xff\xff\xff\xff\xff\xff\xfe\xff\xff\xff:/usr/local/bin/x64-loader:PF' > /proc/sys/fs/binfmt_misc/register
mkdir -p /opt/x64/bin
cp /x64/busybox /opt/x64/bin/busybox
/opt/x64/bin/busybox --install -s /opt/x64/bin

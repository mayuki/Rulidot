# In the guest, as root: Alpine's x86_64 root file system in /tmp/a64, ready for chroot (and apk over http)
sh /x64/setup.sh >/dev/null 2>&1
if [ ! -d /tmp/a64/bin ]; then
    mkdir -p /tmp/a64 && tar -xzf /x64/alpine.tar.gz -C /tmp/a64
    mount -t proc proc /tmp/a64/proc; mount --bind /dev /tmp/a64/dev; mount -t tmpfs tmpfs /tmp/a64/tmp
    cp /etc/resolv.conf /tmp/a64/etc/
    sed -i "s/https:/http:/" /tmp/a64/etc/apk/repositories
    chroot /tmp/a64 apk update >/dev/null 2>&1
fi

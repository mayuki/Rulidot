# Only for the single-use API 34 base VM. Loading a policy affects the whole
# guest kernel, including processes in other mount namespaces.
check_domain() {
    actual=$(tr -d '\000' <"/proc/$1/attr/current")
    if [ "$actual" != "u:r:$2:s0" ]; then
        echo "Unexpected SELinux domain for PID $1: $actual (expected $2)" >&2
        return 1
    fi
    echo "SELinux PID=$1 $actual"
}

load_android_policy() {
    grep -qw 'kw.root=base' /proc/cmdline && test -b /dev/wda2 || {
        echo "Android policy requires the disposable base guest" >&2
        return 1
    }
    test -d /sys/fs/selinux || {
        echo "Rebuild the Binder kernel with CONFIG_SECURITY_SELINUX" >&2
        return 1
    }
    policy=/vendor/etc/selinux/precompiled_sepolicy
    platform=/system/etc/selinux/plat_sepolicy_and_mapping.sha256
    test "$(cat "$platform")" = "$(cat "$policy.plat_sepolicy_and_mapping.sha256")"
    # The host already checks the SDK disk. Pin the policy before loading it.
    echo "ff63bf66d362c15d1f3b9722e46d4d3265b544b70be065a29b6b7715bfd146ef  $policy" | sha256sum -c -
    mount -t selinuxfs selinuxfs /sys/fs/selinux
    test "$(cat /sys/fs/selinux/enforce)" = 0 && test ! -d /sys/fs/selinux/class/process || {
        echo "Expected an uninitialized, permissive guest" >&2
        return 1
    }
    # selinuxfs takes a complete binary policy in one write.
    dd if="$policy" of=/sys/fs/selinux/load bs=1048576
    test -d /sys/fs/selinux/class/process
    echo "Android 14 SELinux policy loaded (permissive)"
    # This shell performs second-stage init's service launches. Let the
    # policy select domains from the real executable labels on the SDK disk.
    printf 'u:r:init:s0' >/proc/self/attr/current
    check_domain "$$" init
}

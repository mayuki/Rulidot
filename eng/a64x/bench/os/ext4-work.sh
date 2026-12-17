#!/bin/bash
# Work on an ext4 file system that is mostly the kernel's: many small files made, renamed, read again from the disk
# and removed, each step by one process, and a tree of larger files copied. For the data disk of a distro (run it
# as root: `sudo -n bash /b/ext4-work.sh /data/w` on Debian with --data FILE). Each step prints its time as the
# scripts of eng/a64x/bench do ("@@ NAME rc=R ms=T"), for ab.py. docs/guest-cpu-engine.md, The kernel's CRC-32C.
#   ext4-work.sh [DIRECTORY [FILES]]     default: /data/w and 20,000 files
D=${1:-/data/w}
N=${2:-20000}
t() { local name=$1; shift; local a=$(date +%s%N); "$@" > /tmp/ext4-work.out 2>&1; local rc=$?; local b=$(date +%s%N); echo "@@ $name rc=$rc ms=$(( (b - a) / 1000000 ))"; [ $rc -eq 0 ] || { head -5 /tmp/ext4-work.out; failed=1; }; }
make() { perl -e 'my ($d, $n) = @ARGV; for my $i (0 .. $n - 1) { my $s = "$d/s" . int($i / 100); mkdir $s unless $i % 100; open(my $f, ">", "$s/f$i") or die "$s/f$i: $!"; print $f "x" x 100; close $f }' "$D" "$N" && sync; }
rename() { perl -e 'my ($d, $n) = @ARGV; for my $i (0 .. $n - 1) { my $s = "$d/s" . int($i / 100); rename("$s/f$i", "$s/g$i") or die "$s/f$i: $!" }' "$D" "$N" && sync; }
tree() { mkdir -p "$D/tree" && tar -C /usr -cf - share lib | tar -C "$D/tree" -xf - && sync; }
reread() { echo 3 > /proc/sys/vm/drop_caches; [ "$(find "$D" -type f | wc -l)" -ge "$N" ] && du -s "$D" > /dev/null; }
remove() { rm -rf "$D" && sync; }
rm -rf "$D"; mkdir -p "$D" || exit 1
t make make
t rename rename
t tree tree
t reread reread
t remove remove
exit ${failed:-0}

#!/bin/sh
# The programs of docs/guest-cpu-engine.md that come with the guest: the base shell's, and Debian's Perl, gzip and
# sort. The same file runs in the guest and, for the native time, in a chroot of the same root on arm64 Linux.
#   programs.sh base|debian [ROUNDS [NAME...]]      defaults: 3 rounds, every program
# A line for each: the round, the name, the time in ms and a digest of what it printed.
W=${1:-base}; R=${2:-3}
[ $# -gt 2 ] && { shift 2; ONLY=" $* "; } || ONLY=
D=${TMPDIR:-/tmp}/programs; mkdir -p "$D"; cd "$D" || exit 1

# Microseconds. The base shell's date has seconds alone; its adjtimex prints the clock's microseconds, or
# nanoseconds where the kernel keeps those (STA_NANO, 8192 in the status).
if [ "$W" = base ]; then
  now() {
    adjtimex | { while read -r a b c; do
      case "$a" in status:) st=$b ;; time.tv_sec:) s=$b ;; time.tv_usec:) u=$b ;; esac
    done; [ $((st & 8192)) -ne 0 ] && u=$((u / 1000)); echo $((s * 1000000 + u)); }
  }
else
  now() { echo $(($(date +%s%N) / 1000)); }
fi
t() {
  case "$ONLY" in "") ;; *" $1 "*) ;; *) return ;; esac
  a=$(now); "$1" > out.txt 2>&1; b=$(now); d=$(md5sum < out.txt); u=$(((b - a) / 100))
  echo "@@ $r $1 $((u / 10)).$((u % 10)) ${d%${d#????????}}"
}

# The base shell's
syscalls() { dd if=/dev/zero of=/dev/null bs=512 count=100000 2>/dev/null; }
pipe() { dd if=/dev/zero bs=512 count=20000 2>/dev/null | dd of=/dev/null bs=512 2>/dev/null; }
loop() { i=0; while [ $i -lt 20000 ]; do i=$((i+1)); done; echo $i; }
awksum() { seq 1 300000 | awk '{s+=$1} END {print s}'; }
sortr() { seq 1 100000 | sort -r | tail -1; }
md5() { dd if=/dev/zero bs=1M count=32 2>/dev/null | md5sum; }
gzip1() { gzip -nc < small.txt | md5sum; }
processes() { i=0; while [ $i -lt 300 ]; do "$E"; i=$((i+1)); done; }

# Debian's
perlhash() { perl -e 'my %h; my $s = 0; for my $i (1..1000000) { $h{"k" . ($i * 7919 % 100003)} .= chr(65 + $i % 26); $s += length("x$i") } print "$s ", scalar(keys %h), "\n"'; }
perlsort() { perl -e 'my @a = map { ($_ * 7919) % 1000003 } 1..300000; @a = sort { $a <=> $b } @a; print join(",", @a[0..9]), "\n"'; }
perlregex() { perl -ne '$n++ if /(\d)\1(\d)\2/; $m += $1 if /^(\d+)7$/; END { print "$n $m\n" }' large.txt; }
gzip9() { gzip -9n < large.txt | md5sum; }
sortrn() { sort -rn large.txt | md5sum; }

if [ "$W" = base ]; then
  E=/bin/true; P="syscalls pipe loop awksum sortr md5 gzip1 processes"; seq 1 200000 > small.txt
else
  E=/usr/bin/true; P="perlhash perlsort perlregex gzip9 sortrn processes"; seq 1 1000000 > large.txt
fi
r=1
while [ $r -le $R ]; do for p in $P; do t $p; done; r=$((r+1)); done
rm -rf "$D"

#!/bin/sh
# The base shell's workloads of docs/architecture.md, each timed by the kernel's uptime (10 ms), in the form ab.py
# reads: a step's exit status (its last command's) and a digest of what it printed, which every build must agree on.
now() { read up rest < /proc/uptime; s=${up%.*}; c=${up#*.}; c=${c#0}; echo $(( s * 100 + c )); }
t() { name=$1; shift; a=$(now); "$@" >/tmp/shell-work.out 2>&1; rc=$?; b=$(now); echo "@@ $name rc=$rc ms=$(( (b - a) * 10 )) $(md5sum < /tmp/shell-work.out | cut -c1-8)"; }
loop() { i=0; while [ $i -lt 60000 ]; do i=$((i+1)); done; }
awks() { seq 1 900000 | awk '{s+=$1} END {print s}'; }
sorts() { seq 1 300000 | sort -r | tail -1; }
md5() { dd if=/dev/zero bs=1M count=96 2>/dev/null | md5sum; }
gz() { seq 1 600000 | gzip -c | wc -c; }
for r in 1 2; do t loop$r loop; t awk$r awks; t sort$r sorts; t md5sum$r md5; t gzip$r gz; done

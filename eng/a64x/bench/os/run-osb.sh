#!/bin/sh
# Runs every mode of osb (as $1, with the least program $2) once. docs/process-start-performance.md.
O=$1; T=$2
for m in "empty 10000000" "getppid 1000000" "clock 1000000" "read 500000" "write 500000" "stat 300000" "open 200000" "mmap 100000" "fault 50000" "touch 50000" "mprotect 100000" "selfpipe 200000" "pipe 50000" "yield 500000" "fork 2000" "vfork 2000" "forkexec 2000" "vforkexec 2000" "spawn 2000" "thread 5000" "signal 200000"; do $O $m; done
$O forkexec 2000 $T

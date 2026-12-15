#!/bin/sh
# Loops of process starts by a shell (busybox's, in the base shell), timed by the kernel's uptime (10 ms): $1
# processes each. docs/process-start-performance.md.
N=${1:-1500}
now() { read up rest < /proc/uptime; s=${up%.*}; c=${up#*.}; c=${c#0}; echo $(( s * 100 + c )); }
t() { # t NAME COMMAND...: runs it, prints the time and the time a process
  name=$1; shift
  a=$(now)
  "$@"
  b=$(now)
  echo "$name $N $(( (b - a) * 10 )) ms $(( (b - a) * 10000 / N )) us/op"
}
loop_true() { i=0; while [ $i -lt $N ]; do /bin/true; i=$((i+1)); done; }
loop_subshell() { i=0; while [ $i -lt $N ]; do (:); i=$((i+1)); done; }
loop_cmdsubst() { i=0; while [ $i -lt $N ]; do x=$(echo x); i=$((i+1)); done; }
loop_pipe() { i=0; while [ $i -lt $N ]; do echo x | cat >/dev/null; i=$((i+1)); done; }
t sh-true loop_true
t sh-true loop_true
t sh-subshell loop_subshell
t sh-cmdsubst loop_cmdsubst
t sh-pipe loop_pipe

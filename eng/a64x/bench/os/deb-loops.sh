#!/bin/bash
# Loops of process starts on a distro (dynamically linked programs), timed by bash: $1 processes each (perl a
# fifth as many: its line's time for a process is to be taken five times). docs/process-start-performance.md.
N=${1:-500}
t() { local name=$1; shift; local a=$(date +%s%N); "$@"; local b=$(date +%s%N); echo "$name $N $(( (b - a) / 1000000 )) ms $(( (b - a) / N / 1000 )) us/op"; }
loop_true() { local i=0; while [ $i -lt $N ]; do /bin/true; i=$((i+1)); done; }
loop_subshell() { local i=0; while [ $i -lt $N ]; do (:); i=$((i+1)); done; }
loop_cmdsubst() { local i=0; while [ $i -lt $N ]; do x=$(echo x); i=$((i+1)); done; }
loop_ls() { local i=0; while [ $i -lt $N ]; do ls / >/dev/null; i=$((i+1)); done; }
loop_sh() { local i=0; while [ $i -lt $N ]; do sh -c : ; i=$((i+1)); done; }
loop_bash() { local i=0; while [ $i -lt $N ]; do bash -c : ; i=$((i+1)); done; }
loop_pipe() { local i=0; while [ $i -lt $N ]; do echo x | cat >/dev/null; i=$((i+1)); done; }
loop_sed() { local i=0; while [ $i -lt $N ]; do echo hello | sed s/l/L/ >/dev/null; i=$((i+1)); done; }
loop_perl() { local i=0; while [ $i -lt $((N/5)) ]; do perl -e 1; i=$((i+1)); done; }
t true loop_true; t true loop_true; t subshell loop_subshell; t cmdsubst loop_cmdsubst; t ls loop_ls; t sh-c loop_sh; t bash-c loop_bash; t pipe loop_pipe; t sed loop_sed
t "perl(N/5)" loop_perl

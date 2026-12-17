# The same workloads with the BusyBox first in PATH: seconds by the guest's clock, one line each.
#   sh workloads.sh <label>
t() { s=$(/x64/now); "$@" > /dev/null 2>&1; e=$(/x64/now); printf "%-12s %-44s %8.3f\n" "$label" "$name" "$(echo "$s $e" | awk "{ print \$2 - \$1 }")"; }
label=$1
cd /tmp
[ -f /tmp/w64m ] || dd if=/dev/zero of=/tmp/w64m bs=1M count=64 2>/dev/null
name="shell loop, 400,000 times round"; t sh -c 'i=0; while [ $i -lt 400000 ]; do i=$((i+1)); done'
name="awk, three million additions of floats"; t awk 'BEGIN { s = 0; for (i = 0; i < 3000000; i++) s += i * 0.5; print s }'
name="sha256sum of 64 MiB"; t sha256sum /tmp/w64m
name="600,000 numbers through gzip -9 and back"; t sh -c 'seq 600000 | gzip -9 | gunzip | wc -l'
name="awk and sort -n of 200,000 numbers"; t sh -c 'awk "BEGIN { srand(1); for (i = 0; i < 200000; i++) print int(rand() * 1000000) }" | sort -n | tail -1'
name="dd, 400,000 system calls"; t dd if=/dev/zero of=/dev/null bs=1 count=200000
name="dd to dd through a pipe, 50,000 blocks"; t sh -c 'dd if=/dev/zero bs=512 count=50000 | dd of=/dev/null bs=512'
name="1,000 processes, one after the other"; t sh -c "i=0; while [ \$i -lt 1000 ]; do $(which true); i=\$((i+1)); done"

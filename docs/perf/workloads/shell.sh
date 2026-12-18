t(){ s=$(cat /proc/uptime|cut -d' ' -f1); eval "$2" >/dev/null 2>&1; e=$(cat /proc/uptime|cut -d' ' -f1); echo "$1: $(awk "BEGIN{print $e-$s}") s"; }
for r in 1 2 3; do echo "round $r"
t loop100k 'i=0; while [ $i -lt 100000 ]; do i=$((i+1)); done'
t uptime20k 'i=0; while [ $i -lt 20000 ]; do read x < /proc/uptime; i=$((i+1)); done'
t sort 'seq 100000 | sort -r'
t sha256 'dd if=/dev/zero bs=1M count=16 | sha256sum'
t dd32 'dd if=/dev/zero of=/tmp/f bs=1M count=32; cat /tmp/f >/dev/null; rm /tmp/f'
t true300 'i=0; while [ $i -lt 300 ]; do /bin/true; i=$((i+1)); done'
done

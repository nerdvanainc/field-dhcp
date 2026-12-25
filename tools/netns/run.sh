#!/bin/bash
# Isolated LAN test. Run: unshare -Urnm --pid --fork --mount-proc bash run.sh <cli>
# Topology: server ns (this one) s0 -- br0 in lan ns -- c1 (dhcp client ns), c2 (static device ns)
CLI=$1
export PATH=$PATH:/sbin:/usr/sbin DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1
W=$(mktemp -d); mount -t tmpfs tmpfs /var/lib; mount -t tmpfs tmpfs /run
ip link set lo up
ns() { unshare -n sleep 600 & eval "$1=$!"; }
ns LAN; ns C1; ns C2; sleep 0.5
in_() { local p=$1; shift; nsenter -t "$p" -n "$@"; }
ip link add s0 type veth peer name l0; ip link set l0 netns $LAN
ip link add x1 type veth peer name l1; ip link set l1 netns $LAN; ip link set x1 netns $C1
ip link add x2 type veth peer name l2; ip link set l2 netns $LAN; ip link set x2 netns $C2
in_ $LAN ip link add br0 type bridge; in_ $LAN ip link set br0 up
for i in 0 1 2; do in_ $LAN ip link set l$i master br0; in_ $LAN ip link set l$i up; done
ip link set s0 up
in_ $C1 ip link set lo up; in_ $C1 ip link set x1 up; in_ $C2 ip link set lo up; in_ $C2 ip link set x2 up
cat > $W/hook.sh <<'H'
#!/bin/sh
echo "udhcpc $1 ip=$ip mask=$subnet router=$router ntp=$ntpsrv lease=$lease server=$serverid"
case $1 in deconfig) ip addr flush dev $interface;; bound|renew) ip addr replace $ip/24 dev $interface;; esac
H
chmod +x $W/hook.sh
section() { echo; echo "=== $*"; }
start() { $CLI start --adapter s0 --address 192.168.100.1/24 --no-elevate "$@" > $W/srv.log 2>&1 & SRV=$!
  for i in $(seq 100); do grep -q "state Running" $W/srv.log && break; sleep 0.2; done; }
stop() { kill -TERM $SRV; wait $SRV; echo "server exit $?"; }
client() { in_ $C1 busybox udhcpc -i x1 -f -q -n -t 4 -T 1 -s $W/hook.sh "$@" 2>&1; }

section "adapters"; $CLI adapters
section "1 grant with a real client"
start; client -x hostname:testdev
section "2 dhclient (INIT-REBOOT on second run)"
in_ $C1 ip addr flush dev x1
D="-1 -v -sf $W/dhc.sh -lf $W/dhc.leases -pf $W/dhc.pid"
printf '#!/bin/sh\ncase $reason in BOUND|REBOOT|RENEW) echo "dhclient $reason $new_ip_address"; ip addr replace $new_ip_address/24 dev $interface;; esac\n' > $W/dhc.sh; chmod +x $W/dhc.sh
in_ $C1 timeout 20 dhclient $D x1 2>&1 | grep -E "DHCP|bound|BOUND|REBOOT"
in_ $C1 pkill -x dhclient; kill $(cat $W/dhc.pid) 2>/dev/null; in_ $C1 ip addr flush dev x1
in_ $C1 timeout 20 dhclient $D x1 2>&1 | grep -E "DHCP|bound|BOUND|REBOOT"
OLD=$(in_ $C1 ip -4 -o addr show x1 | awk '{print $4}' | cut -d/ -f1); echo "device has $OLD"
section "3 renew and release"
kill $(cat $W/dhc.pid) 2>/dev/null; sleep 0.3
in_ $C1 busybox udhcpc -i x1 -f -R -s $W/hook.sh > $W/ren.log 2>&1 & sleep 3
U=$(pgrep -f "busybox udhcpc" | tail -1); kill -USR1 $U; sleep 1; kill -TERM $U; sleep 0.5; cat $W/ren.log
section "4 static device already uses the address the client asks for"
OLD=$(in_ $C1 true; grep -oE "address [0-9.]+" $W/dhc.leases | tail -1 | tr -dc '0-9.'); [ -n "$OLD" ] || OLD=$(grep -oE "fixed-address [0-9.]+" $W/dhc.leases | tail -1 | cut -d' ' -f2)
in_ $C2 ip addr add $OLD/24 dev x2; in_ $C1 ip addr flush dev x1
in_ $C1 timeout 20 dhclient $D x1 2>&1 | grep -E "DHCP|bound|BOUND|REBOOT"
echo "static device: $OLD, dhcp device: $(in_ $C1 ip -4 -o addr show x1 | awk '{print $4}')"
kill $(cat $W/dhc.pid) 2>/dev/null
section "server log"; cat $W/srv.log
section "5 stop restores"; cat /var/lib/simple-dhcp/restore.json 2>/dev/null; echo; stop; ip -4 -o addr show s0; ls /var/lib/simple-dhcp
section "6 kill -9 then restore"
start; kill -9 $SRV; wait $SRV 2>/dev/null; echo "after kill:"; ip -4 -o addr show s0; ls /var/lib/simple-dhcp
$CLI restore --no-elevate; echo "restore exit $?"; ip -4 -o addr show s0; ls /var/lib/simple-dhcp
section "7 another DHCP server is present"
in_ $C2 ip addr flush dev x2; in_ $C2 ip addr add 10.9.9.1/24 dev x2
printf 'start 10.9.9.50\nend 10.9.9.60\ninterface x2\nlease_file %s/l\npidfile %s/p\noption subnet 255.255.255.0\n' $W $W > $W/d.conf; touch $W/l
if busybox udhcpd --help 2>&1 | grep -q Usage; then in_ $C2 busybox udhcpd -f $W/d.conf > /dev/null 2>&1 & sleep 1; start; cat $W/srv.log; kill -TERM $SRV 2>/dev/null; wait $SRV; ip -4 -o addr show s0
else echo "busybox has no udhcpd"; fi
kill $LAN $C1 $C2 2>/dev/null

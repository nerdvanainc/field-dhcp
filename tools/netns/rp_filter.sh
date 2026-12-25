#!/bin/bash
# Isolated LAN test. Run: unshare -Urnm --pid --fork --mount-proc bash rp_filter.sh <cli>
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

echo "default s0 rp_filter: $(cat /proc/sys/net/ipv4/conf/s0/rp_filter) all: $(cat /proc/sys/net/ipv4/conf/all/rp_filter)"; section "7 another DHCP server is present"
in_ $C2 ip addr flush dev x2; in_ $C2 ip addr add 10.9.9.1/24 dev x2
printf 'start 10.9.9.50\nend 10.9.9.60\ninterface x2\nlease_file %s/l\npidfile %s/p\noption subnet 255.255.255.0\n' $W $W > $W/d.conf; touch $W/l
if busybox udhcpd --help 2>&1 | grep -q Usage; then in_ $C2 busybox udhcpd -f $W/d.conf > $W/u.log 2>&1 & sleep 1
cat > $W/sniff.py <<'P'
import socket,time,sys
s=socket.socket(socket.AF_PACKET,socket.SOCK_RAW,socket.htons(0x800)); s.bind(("s0",0)); s.settimeout(0.2)
u=socket.socket(socket.AF_INET,socket.SOCK_DGRAM); 
end=time.time()+7; t0=time.time()
while time.time()<end:
    try: d,_=s.recvfrom(2000)
    except socket.timeout: continue
    if d[23]==17: print("frame t=%.2f %s -> %s ports %d->%d"%(time.time()-t0,".".join(map(str,d[26:30])),".".join(map(str,d[30:34])),d[34]*256+d[35],d[36]*256+d[37]))
P
for m in "0 0" "1 1" "2 2" ; do set -- $m
echo 0 > /proc/sys/net/ipv4/conf/all/rp_filter; 
echo $1 > /proc/sys/net/ipv4/conf/s0/rp_filter; echo "== rp_filter all=$(cat /proc/sys/net/ipv4/conf/all/rp_filter) s0=$(cat /proc/sys/net/ipv4/conf/s0/rp_filter)"
grep -E "TcpExt" /proc/net/netstat | awk 'NR==1{for(i=1;i<=NF;i++)if($i=="IPReversePathFilter")c=i} NR==2{print "rpf drops before",$c}'
python3 -u $W/sniff.py > $W/sn & start; cat $W/srv.log; kill -TERM $SRV 2>/dev/null; wait $SRV; sleep 3; cat $W/sn
grep -E "TcpExt" /proc/net/netstat | awk 'NR==1{for(i=1;i<=NF;i++)if($i=="IPReversePathFilter")c=i} NR==2{print "rpf drops after",$c}'
done
else echo "busybox has no udhcpd"; fi
kill $LAN $C1 $C2 2>/dev/null

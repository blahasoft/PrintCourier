#!/bin/bash
# Prints through a real CUPS with simulated printers. Runs as root in a throwaway container with cups, cups-filters,
# ghostscript, python3 and dotnet, and a user "jan": run.sh <printcourier.dll>
dir=$(cd "$(dirname "$0")" && pwd); app=$1; failed=0
export LANG=C.UTF-8 PRINTCOURIER_LANG=en
install -m 755 "$dir/testdev" /usr/lib/cups/backend/testdev
mkdir -p /run/cups /tmp/out && chmod 777 /tmp/out; rm -f /tmp/out/*; echo ok > /tmp/out/zebra.mode
cupsd; for i in $(seq 30); do lpstat -r 2>/dev/null | grep -q "is running" && break; sleep .2; done
python3 "$dir/zebra.py" 9103 /tmp/out/zebra.bin /tmp/out/zebra.mode & trap 'kill %1' EXIT
{
  lpadmin -p Zebra -E -v socket://127.0.0.1:9103 -m raw
  lpadmin -p ZebraOff -E -v socket://127.0.0.1:9199 -m raw
  for name in Usb UsbEmpty UsbGone UsbFail UsbSlow; do lpadmin -p $name -E -v testdev:/$name -m raw; done
  lpadmin -p Stopped -E -v testdev:/Stopped -m raw; cupsdisable Stopped
  lpadmin -p Laser -E -v testdev:/Laser -m drv:///sample.drv/generic.ppd
  lpadmin -p LaserOff -E -v socket://127.0.0.1:9198 -m drv:///sample.drv/generic.ppd
  lpadmin -d Laser
} 2>&1 | grep -v deprecated
echo empty > /tmp/out/UsbEmpty.mode; echo gone > /tmp/out/UsbGone.mode; echo fail > /tmp/out/UsbFail.mode; echo slow > /tmp/out/UsbSlow.mode
cd /tmp && printf '^XA^FO40,40^FDHi^FS^XZ' > label.zpl
printf '%%!PS\n<</PageSize [288 432]>> setpagedevice /Helvetica findfont 30 scalefont setfont 40 200 moveto (Label 100x150) show showpage' > label.ps
ps2pdf label.ps label.pdf; printf 'not a pdf' > bad.pdf; chmod a+r label.* bad.pdf

agent() { su jan -c "PRINTCOURIER_LANG=en dotnet $app $*" 2>&1; }
# check <expected exit code> <expected text> <arguments>
check() {
  local code=$1 text=$2 out start=$SECONDS; shift 2
  out=$(agent "$@"); local got=$?
  if [ $got = "$code" ] && grep -qF -- "$text" <<< "$out"; then echo "ok   $* ($((SECONDS - start)) s): $out" | head -1
  else echo "FAIL $* -> $got: $out"; return 1; fi
}
agent printers
pids=()
( check 0 Printed. print Zebra label.zpl && echo paper > /tmp/out/zebra.mode && check 1 "out of labels" print Zebra label.zpl &&
  echo silent > /tmp/out/zebra.mode && check 0 Printed. print Zebra label.zpl ) & pids+=($!)
check 1 "does not answer" print ZebraOff label.zpl & pids+=($!)
check 0 Printed. print Usb label.zpl & pids+=($!)
check 1 "out of paper). The job was removed" print UsbEmpty label.zpl & pids+=($!)
check 1 "not responding). The job was removed" print UsbGone label.zpl & pids+=($!)
check 1 "" print UsbFail label.zpl & pids+=($!)
check 0 Printed. print UsbSlow label.zpl & pids+=($!)
check 1 "queue is stopped" print Stopped label.zpl & pids+=($!)
( check 0 Printed. print Laser label.pdf; check 1 "" print Laser bad.pdf ) & pids+=($!)
check 1 "not responding). The job was removed" print LaserOff label.pdf & pids+=($!)
check 1 "no printer" print Nope label.zpl & pids+=($!)
for pid in "${pids[@]}"; do wait "$pid" || failed=1; done
[ "$(grep -c 'FDHi' /tmp/out/zebra.bin)" = 2 ] && cmp -s label.zpl /tmp/out/Usb.bin && head -c 4 /tmp/out/Laser.bin | grep -q '%!PS' || { echo "FAIL printed data"; ls -la /tmp/out; failed=1; }
echo "left in the queues:"; lpstat -o
exit $failed

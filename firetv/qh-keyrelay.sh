#!/system/bin/sh
# Quiet Home key relay (Samsung Tizen TV running Quiet Home):
# a key on the Fire TV remote tells Quiet Home to switch the TV to HDMI 2 at once.
# Started at boot by Magisk (service.d). Key for the TV's LAN API: /data/adb/qh-lan-key (root only).
TV=192.168.1.50   # IP of your Samsung TV
PORT=8140
LOG=/data/local/tmp/qh-keyrelay.log
sleep 40
KEY=$(cat /data/adb/qh-lan-key 2>/dev/null)
[ -z "$KEY" ] && exit 0
# input devices that are not the remote (HDMI power events, key-combo device)
SKIP=$(getevent -pl 2>/dev/null | awk '/^add device/{d=$4} /name:/{ if ($0 ~ /hdmipower|kcmouse/) print d }' | tr '\n' ' ')
echo "$(date +%T) start, skip: $SKIP" >> $LOG
while true; do
  last=0
  getevent -ql 2>/dev/null | while read -r dev type code val; do
    [ "$type" = "EV_KEY" ] || continue
    [ "$val" = "DOWN" ] || continue
    case " $SKIP " in *" ${dev%:} "*) continue ;; esac
    now=$(date +%s)
    [ $((now - last)) -lt 3 ] && continue
    last=$now
    printf 'POST /api/qh/firetv-key HTTP/1.0\r\nHost: %s\r\nX-QH-Key: %s\r\nContent-Length: 0\r\n\r\n' "$TV" "$KEY" | nc -w 2 "$TV" "$PORT" >/dev/null 2>&1 &
    [ -f $LOG ] && [ $(stat -c %s $LOG) -gt 65536 ] && : > $LOG
    echo "$(date +%T) $dev $code" >> $LOG
  done
  sleep 5
done

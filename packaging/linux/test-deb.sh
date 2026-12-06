#!/bin/sh
# Smoke test for the .deb inside a throwaway Debian container (no systemd there, so the service is started by hand).
#   docker run --rm -v "$PWD/dist:/dist" debian:bookworm-slim sh /dist/../packaging/linux/test-deb.sh
set -eu
export DEBIAN_FRONTEND=noninteractive
apt-get update -qq >/dev/null
apt-get install -y -qq --no-install-recommends curl ffmpeg >/dev/null 2>&1
apt-get install -y -qq /dist/camwall_*_amd64.deb >/dev/null 2>&1 && echo "PASS install: .deb installed with its dependencies"
id camwall >/dev/null && echo "PASS account: system user 'camwall' created ($(id -nG camwall))"
[ -x /usr/lib/camwall/network-helper ] && echo "PASS helper installed: $(stat -c '%U %a' /usr/lib/camwall/network-helper)"
visudo -cf /etc/sudoers.d/camwall >/dev/null && echo "PASS sudoers rule valid: $(stat -c '%a' /etc/sudoers.d/camwall)"
mkdir -p /var/lib/camwall && chown camwall:camwall /var/lib/camwall
su -s /bin/sh camwall -c "DOTNET_BUNDLE_EXTRACT_BASE_DIR=/var/lib/camwall/.net /opt/camwall/CamWall --home /var/lib/camwall >/tmp/out.log 2>&1 &"
i=0; until curl -s -o /dev/null http://localhost:8088/api/me; do i=$((i+1)); [ $i -gt 30 ] && { echo "FAIL server didn't start"; cat /tmp/out.log; exit 1; }; sleep 1; done
echo "PASS server: $(curl -s http://localhost:8088/api/me)"
echo "PASS pages: $(for u in / /settings /login; do curl -s -o /dev/null -w "$u=%{http_code} " http://localhost:8088$u; done)"
su -s /bin/sh camwall -c "sudo -n /usr/lib/camwall/network-helper status" >/tmp/h.txt 2>&1 && echo "PASS helper via sudo as camwall: $(cat /tmp/h.txt)" || echo "FAIL helper via sudo: $(cat /tmp/h.txt)"
su -s /bin/sh camwall -c "sudo -n /usr/lib/camwall/network-helper remove" >/dev/null 2>&1 && echo "FAIL sudo allowed a command outside the rule" || echo "PASS sudo refuses other helper commands"
su -s /bin/sh camwall -c "sudo -n /bin/sh -c id" >/dev/null 2>&1 && echo "FAIL sudo allowed a shell" || echo "PASS sudo refuses everything else"
printf 'access=network\nport=8088\nallowed=10.0.0.0/8; rm -rf /\n' > /tmp/bad.txt
/usr/lib/camwall/network-helper apply /tmp/bad.txt >/tmp/b.txt 2>&1 && echo "FAIL helper accepted a bad request" || echo "PASS helper rejects bad input: $(cat /tmp/b.txt)"
for k in $(seq 1 20); do grep -q "video:" /var/lib/camwall/data/camwall.log && break; sleep 1; done
echo "INFO $(grep 'video:' /var/lib/camwall/data/camwall.log | tail -1 | cut -c22-)"
echo "INFO $(grep 'mDNS' /var/lib/camwall/data/camwall.log | tail -1 | cut -c22-)"
stat -c 'INFO secret.key mode %a owner %U' /var/lib/camwall/data/secret.key

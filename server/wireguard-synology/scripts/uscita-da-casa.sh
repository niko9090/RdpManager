#!/bin/sh
# «Uscita da casa» di marshmelloVPN (2.2): i PC della VPN possono uscire su Internet dalla rete del NAS (NAT verso
# tutto, non solo verso la LAN). Eseguito SUL NAS come root da deploy-synology.remote.sh (o a mano). Idempotente.
#   uso: uscita-da-casa.sh <percorso di wg0.conf> [comando docker]
# 1) nel wg0.conf (PostUp/PostDown), così vale anche dopo un riavvio del tunnel;
# 2) subito nel contenitore «wireguard», senza fermare il tunnel.
set -eu
CONF="${1:?manca il percorso di wg0.conf}"
DOCKER="${2:-/usr/local/bin/docker}"
NAT='iptables-legacy -t nat -A POSTROUTING -s 10.66.0.0/24 -o eth0 -j MASQUERADE'
NAT_DOWN='iptables-legacy -t nat -D POSTROUTING -s 10.66.0.0/24 -o eth0 -j MASQUERADE'
FWD='iptables-legacy -A FORWARD -i %i -j ACCEPT; iptables-legacy -A FORWARD -o %i -j ACCEPT'
FWD_DOWN='iptables-legacy -D FORWARD -i %i -j ACCEPT; iptables-legacy -D FORWARD -o %i -j ACCEPT'

if [ -f "$CONF" ] && ! grep -qF -- "$NAT" "$CONF"; then
  cp -p "$CONF" "$CONF.prima-uscita"
  if grep -q '^PostUp' "$CONF"; then
    sed -i -e "s|^PostUp = .*|&; $NAT|" -e "s|^PostDown = .*|&; $NAT_DOWN|" "$CONF"
  else
    sed -i "/^ListenPort/a PostUp = $FWD; $NAT\nPostDown = $FWD_DOWN; $NAT_DOWN" "$CONF"
  fi
  echo "[uscita] regola aggiunta a $CONF (copia di prima: $CONF.prima-uscita)"
fi

"$DOCKER" exec wireguard sh -c '
  iptables-legacy -t nat -C POSTROUTING -s 10.66.0.0/24 -o eth0 -j MASQUERADE 2>/dev/null \
    || iptables-legacy -t nat -A POSTROUTING -s 10.66.0.0/24 -o eth0 -j MASQUERADE
  for d in -i -o; do iptables-legacy -C FORWARD $d wg0 -j ACCEPT 2>/dev/null || iptables-legacy -A FORWARD $d wg0 -j ACCEPT; done
' && echo "[uscita] attiva nel contenitore wireguard"

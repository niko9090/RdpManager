#!/bin/sh
# Separazione di rete fra account (rdpm-sync 1.6): applica le regole che rdpm-sync scrive nella cartella condivisa.
#
# rdpm-sync non ha capability e non tocca iptables: a ogni cambio dei PC scrive, in un colpo solo,
# /var/run/wireguard/rdpm-isola.regole, cioè la catena RDPM-ISOLA per «iptables-legacy-restore --noflush».
# Questo ciclo, ogni 5 secondi:
#  - se il file è cambiato (impronta SHA-256) o in FORWARD manca il salto, applica le regole e mette, una volta
#    sola, in cima a FORWARD il salto «-i wg0 -j RDPM-ISOLA»;
#  - scrive in rdpm-isola.applicato l'esito, l'impronta del file applicato e l'ora: rdpm-sync li mostra in /health.
# Senza il file non fa niente e tutto resta com'era. Nel contenitore «wireguard» lo avvia s6 (servizio
# svc-rdpm-isola, vedi il Dockerfile); scrive nel registro del contenitore solo quando cambia qualcosa.
#
# Variabili, tutte facoltative: RDPM_ISOLA_DIR (cartella condivisa), RDPM_ISOLA_IFACE (wg0), RDPM_ISOLA_OGNI
# (secondi fra un giro e l'altro), RDPM_ISOLA_RIPROVA (secondi prima di riprovare regole che non entrano),
# RDPM_ISOLA_IPTABLES e RDPM_ISOLA_RESTORE (i comandi), RDPM_ISOLA_UNA_VOLTA=1 (un giro solo, per le prove).

DIR="${RDPM_ISOLA_DIR:-/var/run/wireguard}"
IFACE="${RDPM_ISOLA_IFACE:-wg0}"
OGNI="${RDPM_ISOLA_OGNI:-5}"
RIPROVA="${RDPM_ISOLA_RIPROVA:-60}"
IPT="${RDPM_ISOLA_IPTABLES:-iptables-legacy}"
RESTORE="${RDPM_ISOLA_RESTORE:-iptables-legacy-restore}"
CATENA=RDPM-ISOLA
REGOLE="$DIR/rdpm-isola.regole"
APPLICATO="$DIR/rdpm-isola.applicato"
COPIA="${TMPDIR:-/tmp}/rdpm-isola.$$"

registra() {
  echo "[isola-account] $*"
}

# esito impronta [messaggio]: lo stato per rdpm-sync, in un colpo solo (file temporaneo e poi mv)
scrivi_stato() {
  {
    echo "esito=$1"
    echo "impronta=$2"
    echo "ora=$(date -u +%Y-%m-%dT%H:%M:%SZ)"
    if [ -n "${3:-}" ]; then echo "messaggio=$3"; fi
  } > "$APPLICATO.tmp" && mv -f "$APPLICATO.tmp" "$APPLICATO"
}

salto_presente() {
  "$IPT" -C FORWARD -i "$IFACE" -j "$CATENA" 2>/dev/null
}

# Applica la copia delle regole. Se il kernel non ha il modulo «conntrack» (succede su DSM), riprova con «state».
applica() {
  if errore=$("$RESTORE" --noflush < "$COPIA" 2>&1); then
    return 0
  fi
  if grep -q -e '-m conntrack --ctstate' "$COPIA"; then
    sed 's/-m conntrack --ctstate/-m state --state/' "$COPIA" > "$COPIA.state"
    if "$RESTORE" --noflush < "$COPIA.state" > /dev/null 2>&1; then
      rm -f "$COPIA.state"
      registra "modulo conntrack assente: uso -m state"
      return 0
    fi
    rm -f "$COPIA.state"
  fi
  return 1
}

ultima=""
fallita=""
quando=0
while :; do
  # si lavora su una copia: rdpm-sync può sostituire il file in qualunque momento
  if [ -f "$REGOLE" ] && cp "$REGOLE" "$COPIA" 2>/dev/null; then
    impronta=$(sha256sum "$COPIA" | cut -d ' ' -f 1)
    adesso=$(date +%s)
    if [ "$impronta" = "$fallita" ] && [ $((adesso - quando)) -lt "$RIPROVA" ]; then
      : # le stesse regole non sono entrate da poco: si riprova più tardi
    elif [ "$impronta" != "$ultima" ] || ! salto_presente; then
      errore=""
      if applica && { salto_presente || errore=$("$IPT" -I FORWARD 1 -i "$IFACE" -j "$CATENA" 2>&1); }; then
        ultima="$impronta"
        fallita=""
        scrivi_stato ok "$impronta"
        registra "regole applicate ($impronta)"
      else
        messaggio=$(printf '%s\n' "${errore:-salto in FORWARD non inserito}" | head -n 1 | cut -c 1-200)
        ultima=""
        fallita="$impronta"
        quando="$adesso"
        scrivi_stato errore "$impronta" "$messaggio"
        registra "regole NON applicate: $messaggio (si riprova fra $RIPROVA secondi)"
      fi
    fi
    rm -f "$COPIA"
  fi
  if [ "${RDPM_ISOLA_UNA_VOLTA:-}" = 1 ]; then
    break
  fi
  sleep "$OGNI"
done

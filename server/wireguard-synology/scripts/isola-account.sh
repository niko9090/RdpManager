#!/bin/sh
# Separazione di rete fra account (rdpm-sync 1.6): applica le regole che rdpm-sync scrive nella cartella condivisa.
#
# rdpm-sync non ha capability e non tocca iptables: a ogni cambio dei PC scrive, in un colpo solo,
# /var/run/wireguard/rdpm-isola.regole, cioè la catena RDPM-ISOLA per «iptables-legacy-restore --noflush».
# Questo ciclo, ogni 5 secondi:
#  - controlla che il file abbia solo le righe che rdpm-sync scrive (catena RDPM-ISOLA, indirizzi IPv4, ACCEPT e DROP):
#    se c'è altro non applica niente e scrive l'errore. rdpm-sync è la parte esposta a Internet, il contenitore ha
#    NET_ADMIN: da quel file non deve poter passare nient'altro;
#  - se il file è cambiato (impronta SHA-256), se il salto «-i wg0 -j RDPM-ISOLA» non è la prima regola di FORWARD o se
#    la catena non ha le regole del file (cambiata a mano), applica le regole e mette il salto in cima a FORWARD, una
#    volta sola, nello stesso restore: legacy-restore cambia la tabella in un colpo solo;
#  - scrive in rdpm-isola.applicato l'esito, l'impronta del file applicato e l'ora: rdpm-sync li mostra in /health.
# Senza il file non fa niente e tutto resta com'era. Nel contenitore «wireguard» lo avvia s6 (servizio svc-rdpm-isola,
# dopo svc-wireguard che accende i tunnel: vedi il Dockerfile); scrive nel registro del contenitore solo quando cambia
# qualcosa. Prima del primo comando iptables aspetta che ci sia wg0 e poi altri 5 secondi, così non prende il lock di
# xtables mentre girano i PostUp. Ogni comando iptables aspetta il lock fino a 5 secondi (-w 5): mai un PostUp di wg-quick
# fallito per colpa di questo ciclo, e mai un giro perso per colpa di un PostUp.
#
# Variabili, tutte facoltative: RDPM_ISOLA_DIR (cartella condivisa), RDPM_ISOLA_IFACE (wg0), RDPM_ISOLA_OGNI
# (secondi fra un giro e l'altro), RDPM_ISOLA_RIPROVA (secondi prima di riprovare regole che non entrano),
# RDPM_ISOLA_IPTABLES e RDPM_ISOLA_RESTORE (i comandi), RDPM_ISOLA_SCHEDE (dove guardare se c'è wg0, /sys/class/net),
# RDPM_ISOLA_ATTESA (secondi dopo wg0 prima del primo iptables, 5), RDPM_ISOLA_UNA_VOLTA=1 (un giro solo, per le prove).

DIR="${RDPM_ISOLA_DIR:-/var/run/wireguard}"
IFACE="${RDPM_ISOLA_IFACE:-wg0}"
OGNI="${RDPM_ISOLA_OGNI:-5}"
RIPROVA="${RDPM_ISOLA_RIPROVA:-60}"
IPT="${RDPM_ISOLA_IPTABLES:-iptables-legacy}"
RESTORE="${RDPM_ISOLA_RESTORE:-iptables-legacy-restore}"
SCHEDE="${RDPM_ISOLA_SCHEDE:-/sys/class/net}"
ATTESA="${RDPM_ISOLA_ATTESA:-5}"
CATENA=RDPM-ISOLA
SALTO="-A FORWARD -i $IFACE -j $CATENA"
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

# Solo le righe che rdpm-sync scrive: commenti, *filter, la dichiarazione della catena, COMMIT e
# «-A RDPM-ISOLA» con -s/-d IPv4/prefisso, -o <scheda>, -p udp|tcp --dport 53, -m conntrack, -j ACCEPT|DROP.
# 0 = il file va bene; altrimenti in «errore» il motivo.
righe_ammesse() {
  estranee=$(grep -Ev \
    -e '^#' \
    -e '^$' \
    -e '^\*filter$' \
    -e "^:$CATENA - \[0:0\]$" \
    -e '^COMMIT$' \
    -e "^-A $CATENA( -[sd] [0-9]{1,3}(\.[0-9]{1,3}){3}/[0-9]{1,2}| -o [A-Za-z0-9_.-]{1,15}| -p (udp|tcp) --dport 53| -m conntrack --ctstate RELATED,ESTABLISHED)* -j (ACCEPT|DROP)$" \
    "$1")
  case $? in
    1) ;;
    0) errore="righe non ammesse nel file delle regole, niente applicato: $(printf '%s\n' "$estranee" | head -n 1 | cut -c 1-80)"
       return 1 ;;
    *) errore="file delle regole non leggibile"
       return 1 ;;
  esac
  if ! grep -qxF '*filter' "$1" || ! grep -qxF 'COMMIT' "$1"; then
    errore="file delle regole senza *filter o COMMIT, niente applicato"
    return 1
  fi
  return 0
}

# Una volta sola, prima del primo comando iptables: aspetta che ci sia la scheda del tunnel e poi altri ATTESA secondi.
# Un wg0.conf di prima ha i PostUp senza -w, che falliscono se trovano il lock occupato e fanno cadere il tunnel.
pronto=""
aspetta_tunnel() {
  if [ -n "$pronto" ]; then
    return 0
  fi
  if [ ! -e "$SCHEDE/$IFACE" ]; then
    registra "aspetto la scheda $IFACE prima di toccare iptables"
    while [ ! -e "$SCHEDE/$IFACE" ]; do
      sleep 1
    done
  fi
  sleep "$ATTESA"
  pronto=1
}

# Il salto è la prima regola di FORWARD e la catena ha tante regole quante il file: se no, qualcuno l'ha cambiata.
in_ordine() {
  [ "$("$IPT" -w 5 -S FORWARD 2>/dev/null | sed -n 2p)" = "$SALTO" ] || return 1
  attese=$(grep -c "^-A $CATENA " "$COPIA")
  presenti=$("$IPT" -w 5 -S "$CATENA" 2>/dev/null | grep -c "^-A $CATENA ")
  [ "$attese" = "$presenti" ]
}

# Le regole del file più, prima di COMMIT, il salto in cima a FORWARD: tolti prima quelli che ci sono già, dovunque
# siano. Tutto in un restore, quindi non c'è mai un momento senza salto.
prepara() {
  salti=$("$IPT" -w 5 -S FORWARD 2>/dev/null | grep -cxF -- "$SALTO")
  awk -v salti="${salti:-0}" -v regola="-i $IFACE -j $CATENA" '
    $0 == "COMMIT" { for (i = 0; i < salti; i++) print "-D FORWARD " regola; print "-I FORWARD 1 " regola }
    { print }
  ' "$COPIA" > "$COPIA.pronta" || { errore="preparazione delle regole non riuscita"; return 1; }
}

# Applica la copia preparata. Se il kernel non ha il modulo «conntrack» (succede su DSM), riprova con «state».
applica() {
  if errore=$("$RESTORE" -w 5 --noflush < "$COPIA.pronta" 2>&1); then
    errore=""
    return 0
  fi
  if grep -q -e '-m conntrack --ctstate' "$COPIA.pronta"; then
    sed 's/-m conntrack --ctstate/-m state --state/' "$COPIA.pronta" > "$COPIA.state"
    if "$RESTORE" -w 5 --noflush < "$COPIA.state" > /dev/null 2>&1; then
      rm -f "$COPIA.state"
      errore=""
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
  if [ -f "$REGOLE" ] && aspetta_tunnel && cp "$REGOLE" "$COPIA" 2>/dev/null; then
    impronta=$(sha256sum "$COPIA" | cut -d ' ' -f 1)
    adesso=$(date +%s)
    if [ "$impronta" = "$fallita" ] && [ $((adesso - quando)) -lt "$RIPROVA" ]; then
      : # le stesse regole non sono entrate da poco: si riprova più tardi
    elif [ "$impronta" != "$ultima" ] || ! in_ordine; then
      if [ "$impronta" = "$ultima" ]; then
        registra "il salto non è in cima a FORWARD o la catena $CATENA è cambiata: riapplico"
      fi
      errore=""
      if righe_ammesse "$COPIA" && prepara && applica && in_ordine; then
        ultima="$impronta"
        fallita=""
        scrivi_stato ok "$impronta"
        registra "regole applicate ($impronta)"
      else
        messaggio=$(printf '%s\n' "${errore:-salto in FORWARD non in cima dopo il restore}" | head -n 1 | cut -c 1-200)
        ultima=""
        fallita="$impronta"
        quando="$adesso"
        scrivi_stato errore "$impronta" "$messaggio"
        registra "regole NON applicate: $messaggio (si riprova fra $RIPROVA secondi)"
      fi
    fi
    rm -f "$COPIA" "$COPIA.pronta"
  fi
  if [ "${RDPM_ISOLA_UNA_VOLTA:-}" = 1 ]; then
    break
  fi
  sleep "$OGNI"
done

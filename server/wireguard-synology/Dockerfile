# linuxserver/wireguard + wireguard-go (userspace) + iptables-legacy.
# Serve su DSM 7.1 (kernel 4.4, senza modulo wireguard e con nf_tables non funzionante):
# l'immagine ufficiale non include wireguard-go.
FROM lscr.io/linuxserver/wireguard:latest
RUN apk add --no-cache wireguard-go iptables-legacy
# Lo script di avvio dell'immagine si blocca (sleep infinity) se manca il modulo del kernel:
# lo sostituiamo con uno che prosegue e lascia fare a wireguard-go.
RUN printf '#!/usr/bin/with-contenv bash\nmkdir -p /config/templates /config/coredns\necho "Uname info: $(uname -a)"\necho "**** Modulo kernel assente: uso wireguard-go (userspace) ****"\n' > /etc/s6-overlay/s6-rc.d/init-wireguard-module/run
ENV WG_QUICK_USERSPACE_IMPLEMENTATION=wireguard-go
# Separazione di rete fra account (rdpm-sync 1.6): il servizio s6 svc-rdpm-isola applica le regole che rdpm-sync
# scrive in /var/run/wireguard (vedi scripts/isola-account.sh e LEGGIMI.md, 6d). Senza quel file non fa niente.
# Parte dopo init-services, come i servizi svc-* di linuxserver, cioè dopo gli init dell'immagine che accendono i
# tunnel. Se l'immagine di base non ha init-services la build si ferma qui: con una dipendenza sconosciuta s6 non
# partirebbe e il contenitore resterebbe giù.
COPY scripts/isola-account.sh /usr/local/bin/isola-account.sh
RUN { test -d /etc/s6-overlay/s6-rc.d/init-services \
      || { echo "manca il servizio s6 init-services nell'immagine di base: controlla la dipendenza di svc-rdpm-isola" >&2; exit 1; }; } \
 && sed -i 's/\r$//' /usr/local/bin/isola-account.sh \
 && chmod 755 /usr/local/bin/isola-account.sh \
 && mkdir -p /etc/s6-overlay/s6-rc.d/svc-rdpm-isola/dependencies.d /etc/s6-overlay/s6-rc.d/user/contents.d \
 && echo longrun > /etc/s6-overlay/s6-rc.d/svc-rdpm-isola/type \
 && printf '#!/usr/bin/with-contenv sh\nexec /usr/local/bin/isola-account.sh\n' > /etc/s6-overlay/s6-rc.d/svc-rdpm-isola/run \
 && chmod 755 /etc/s6-overlay/s6-rc.d/svc-rdpm-isola/run \
 && touch /etc/s6-overlay/s6-rc.d/svc-rdpm-isola/dependencies.d/init-services /etc/s6-overlay/s6-rc.d/user/contents.d/svc-rdpm-isola

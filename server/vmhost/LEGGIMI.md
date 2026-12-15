# PC che ospita la VM del DSM (192.168.10.20)

Il DSM del sync (192.168.10.50) è una VM di VMware Player (`D:\VM\DSM7\DSM7.vmx`) sul PC 192.168.10.20.
Su quel PC, in `C:\Scripts`, ci sono due attività pianificate, entrambe come SYSTEM e senza bisogno di accesso:

- **Avvio VM VMware al boot** (`start-vmware-vms.ps1`): all'accensione avvia le VM (Home Assistant e DSM7).
  Le VM girano in sessione 0, quindi chi entra sul PC non vede la finestra di VMware: non vanno avviate a mano
  una seconda volta.
- **Sorveglianza VM DSM** (`watchdog-dsm.ps1`, in questa cartella): ogni 5 minuti; se la VM è spenta la avvia,
  se il DSM non risponde sulle porte 5000/5001 per 15 minuti la riavvia (prima pulito, poi forzato), al massimo
  una volta ogni 30 minuti. Log: `C:\Scripts\watchdog-dsm.log`. `-Forza` riavvia subito, ma va lanciato come
  SYSTEM (vmrun vede solo le VM avviate dallo stesso utente).

Aggiornare: copiare `watchdog-dsm.ps1` in `C:\Scripts\` sul PC che ospita la VM (scp, utente utente).

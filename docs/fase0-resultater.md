# Fase 0: resultater

Testet 2026-12-15 på Windows 11 (build 26300) med MediaTek-adapter. iOS-version: ikke noteret endnu.

| Test | Resultat |
|---|---|
| iPhone tilbyder MAP og PBAP til pc'en | Ja |
| Kontakter via PBAP | Virker, også mens Phone Link kører (485 hentet) |
| Indbakke via MAP | Virker, når Phone Link er lukket. Blokeret (0x80072740), mens det kørte |
| Nye beskeder via MNS | Virker, under 5 sekunder fra beskedens tidsstempel |
| Notifikationer via ANCS | Virker, når Phone Link er lukket. AccessDenied, mens det kørte |
| iMessage, tekst | Modtaget via både MAP og ANCS |
| iMessage, billede | Kun en standardtekst ("Attachment: ..."). Ingen billeddata, bilagsstørrelse 0 |
| SMS, RCS, gruppebesked | Ikke testet |
| Afsendelse | Virker: modtaget af modtageren som iMessage (blå) |
| Historik | Kun de 10 nyeste i indbakken. Sendte beskeder: 0 |
| Kontaktbilleder | 53 af 485 kontakter (JPEG). Hele hentningen tager 17 sekunder |

## Observationer
- iMessage meldes som `SMS_GSM`. Typefeltet kan derfor ikke bruges til at vise blå/grøn.
- ANCS virker med denne MediaTek-adapter.
- En billedbesked kan genkendes på standardteksten. Appen kan vise "Billede, åbn på iPhone".
- Windows rapporterede ikke iPhonen som enhedstypen telefon. Den genkendes derfor også på sine tjenester.
- Phone Link er sandsynligvis årsag til blokeringerne: begge forsvandt, da det var lukket.

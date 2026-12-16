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
| SMS | Ikke testet |
| Gruppebesked | MAP viser kun afsenderen. Notifikationen (ANCS) viser gruppen som undertitel: "Til dig og ..." |
| Afsendelse til gruppe | Virker: én besked med flere modtagere, modtaget som gruppebesked på Android |
| Afsendelse | Virker: modtaget af modtageren som iMessage (blå) |
| Historik | Kun de 10 nyeste i indbakken. Sendte beskeder: 0 |
| Kontaktbilleder | 53 af 485 kontakter (JPEG). Hele hentningen tager 17 sekunder |

## Observationer
- iMessage meldes som `SMS_GSM`. Typefeltet kan derfor ikke bruges til at vise blå/grøn.
- ANCS virker med denne MediaTek-adapter.
- En billedbesked kan genkendes på standardteksten. Appen kan vise "Billede, åbn på iPhone".
- Windows rapporterede ikke iPhonen som enhedstypen telefon. Den genkendes derfor også på sine tjenester.
- Phone Link er sandsynligvis årsag til blokeringerne: begge forsvandt, da det var lukket.

## Android
Testet 2026-12-16 med en Redmi Note 13 5G.

| Test | Resultat |
|---|---|
| Android tilbyder MAP og PBAP til pc'en | Ja |
| Kontakter | Virker, når adgang er tilladt på telefonen. Ellers afvises forespørgslen (OBEX 0xD3) |
| Historik | Alle beskeder i både indbakke og sendte |
| Nye beskeder live | Virker, både modtagne og dem, der sendes fra telefonen |
| RCS | Læses i begge retninger |
| Afsendelse | Virker som SMS, fremme på 1 sekund |
| To telefoner på én gang | iPhone og Android kan være forbundet samtidig |
| Gruppebesked | Læses og sendes som MMS. Medlemmerne står i brevhovedet (From, To, Cc) |
| MMS med billede | Ikke testet |

- RCS gemmes og meldes som `MMS`. Teksten er pakket som MIME, når bilag er valgt til.
- Uden bilag sender telefonen i stedet et brevhoved (Date, From, To), en tom linje og teksten. Appen bruger den form for ikke at hente hele billeder.
- pc'en kan kun tilbyde én modtager til nye beskeder (MNS), så telefonerne deler den.
- En gruppebesked sendes som `MMS` i ren tekst med alle modtagere i samme besked. Telefonen fjerner CR LF, så linjeskift er LF alene. MIME bliver gemt som synlig tekst.
- En gruppebesked sendt fra pc'en via Android nåede frem på iPhonen, men i sin egen samtale og ikke i RCS-gruppen. MAP kan ikke sende RCS.

## Notifikationer fra iPhone
- iPhonen forbinder selv inden for 5 sekunder, når pc'en udbyder en tjeneste over Bluetooth LE. Uden det skete der intet i 100 sekunder.
- Tidspunkt og tekst er de samme som i MAP, så de to kan parres. Afsenderens navn er kun i notifikationen.

# iPhoneLink: plan og status

`[x]` = lavet og afprøvet. `[ ]` = mangler. Testresultater står i [docs/fase0-resultater.md](docs/fase0-resultater.md).

## Krav
- Brugeren skal kun have en Windows-pc og en iPhone, ingen Mac.
- **En besked, man er ved at skrive, må aldrig gå tabt**, heller ikke når forbindelsen ryger eller appen genstarter.
- Forbindelsen skal genoprette sig selv uden at forstyrre det, man er i gang med.
- Uden kontakt til iPhonen viser appen et banner, og skrivefeltet er skrivebeskyttet. Teksten bliver stående.
- Modtagne billeder kan ikke hentes over Bluetooth. Appen viser "Billede modtaget, åbn på iPhone". Accepteret 2026-12-15.

## Skærmbillede
```
+------------------------+--------------------------------------+
| [+ Ny besked]  [Søg..] |  Anna Jensen                         |
+------------------------+--------------------------------------+
| (o) Anna Jensen    (2) |  Hej, kommer du?                     |
|     Hej, kommer du?    |                   Ja, om 10 minutter |
| (o) Peter Holm         |                                      |
|     Kladde: Jeg kan... |                                      |
|                        +--------------------------------------+
| Forbundet til iPhone   |  [Skriv en besked...         ] [Send]|
+------------------------+--------------------------------------+
```
"Ny besked" åbner et Til-felt, hvor man skriver et navn eller nummer og vælger blandt sine kontakter.

## Fase 0: Bevis det på en rigtig iPhone
- [x] .NET 10 SDK, git-repo og solution
- [x] Protokoller: OBEX, MAP, PBAP, ANCS
- [x] Hente kontakter
- [x] Læse indbakken
- [x] Modtage nye beskeder live
- [x] Modtage notifikationer (ANCS)
- [x] Sende besked, modtaget som iMessage
- [x] iMessage med billede: kun standardtekst, ingen billeddata
- [x] Live-statusvindue
- [x] Måle historik: kun de 10 nyeste indgående, ingen sendte. 53 kontakter har billede
- [ ] Teste SMS, gruppebesked og RCS

## Fase 1: Beskedapp
**Fundament**
- [x] Krypteret lokal database til beskeder, kontakter og kladder
- [x] Samme person samles i én tråd, uanset hvordan nummeret er skrevet
- [x] Automatisk genforbindelse, når iPhonen er i nærheden igen
- [x] Kladde gemmes ved hvert tastetryk og overlever afbrydelse og genstart
- [x] Udgående kø: ingen tabte beskeder og ingen automatiske dobbeltafsendelser

**Skærmbillede**
- [ ] Venstre panel: navn, billede, seneste besked og antal ulæste: bygget, billeder og ulæste mangler øjensyn
- [x] Højre panel: beskedtråd med den historik, der er tilgængelig
- [ ] Nederst til højre: skriv og send, med status på hver besked: bygget, mangler afsendelse fra appen
- [ ] Øverst: "Ny besked" med søgning i kontakter eller frit nummer: bygget, mangler prøve
- [ ] Søgning i samtaler og beskeder: bygget, mangler prøve
- [ ] Forbindelsesstatus og hjælp, når Phone Link blokerer: status virker, hjælpen mangler prøve
- [x] Modtagne bobler med tydeligere farve (den blå beholdes)
- [x] Valgt person til venstre med tydeligere baggrund
- [ ] Tekststørrelse med Ctrl og +/-, nulstil med Ctrl+0, huskes pr. pc: bygget, mangler prøve
- [x] Vinduets placering og størrelse huskes pr. pc
- [ ] Læst på iPhone fjerner ulæst på pc'en: bygget, mangler prøve
- [x] Læst på pc'en markeres som læst på iPhone
- [x] Venstre panel kan trækkes i bredden og foldes sammen, huskes pr. pc
- [x] Fastgør personer øverst i listen, sorteret efter navn, med en nål ved mouseover eller højreklik
- [x] "Om iPhoneLink" med versionsnummer og forfattere

**Windows**
- [ ] Notifikation med svarfelt: bygget, mangler prøve
- [ ] Bakkeikon, så appen kører videre, når vinduet lukkes: bygget, mangler prøve
- [x] Guide til opsætning, kan åbnes igen nederst til venstre
- [ ] Guiden åbner selv, første gang appen bruges: bygget, mangler prøve
- [x] Parring direkte fra appen, med Windows' indstillinger som reserve
- [ ] Vælg mellem flere parrede telefoner: bygget, mangler prøve
- [ ] Besked, når Bluetooth er slået fra på pc'en, eller når adgang til kontakter mangler: bygget, mangler prøve

**Godkendelse**
- [ ] Prøvet mod iPhonen: send, modtag, afbryd og genopret midt i en kladde
- [ ] 24 timers drift inkl. dvale, uden tabte eller dobbelte beskeder

## Fase 2: Opkald og notifikationer
- [ ] Notifikationer fra alle apps
- [ ] Foretage og modtage opkald

## Fase 3: Billeder og filer
- [ ] Sende filer fra pc til iPhone over Wi-Fi via QR-kode
- [ ] Dele billeder fra iPhone til pc via Genveje
- [ ] Vurdere import af gammel historik fra lokal iPhone-backup
- [ ] Vurdere en rigtig iOS-app

## Fase 4: Udgivelse
- [ ] MSIX-pakke og signering
- [ ] Automatisk start og opdateringer
- [ ] Test på flere Bluetooth-adaptere og Windows 10
- [ ] Privatlivspolitik og Microsoft Store

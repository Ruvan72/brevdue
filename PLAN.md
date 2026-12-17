# iPhoneLink: plan og status

`[x]` = lavet og afprøvet. `[ ]` = mangler. Testresultater står i [docs/fase0-resultater.md](docs/fase0-resultater.md).

## Krav
- Brugeren skal kun have en Windows-pc og en iPhone eller Android-telefon, ingen Mac.
- Flere telefoner kan bruges på én gang. **Et svar må aldrig gå ud fra det forkerte nummer.**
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
- [x] Modtage RCS
- [ ] Teste SMS
- [x] Teste gruppebesked

## Fase 1: Beskedapp
**Fundament**
- [x] Krypteret lokal database til beskeder, kontakter og kladder
- [x] Samme person samles i én tråd, uanset hvordan nummeret er skrevet
- [x] Automatisk genforbindelse, når iPhonen er i nærheden igen
- [x] Kladde gemmes ved hvert tastetryk og overlever afbrydelse og genstart
- [x] Udgående kø: ingen tabte beskeder og ingen automatiske dobbeltafsendelser

**Skærmbillede**
- [x] Venstre panel: navn, billede, seneste besked og antal ulæste
- [x] Højre panel: beskedtråd med den historik, der er tilgængelig
- [x] Nederst til højre: skriv og send, med status på hver besked
- [x] Øverst: "Ny besked" med søgning i kontakter eller frit nummer
- [x] Søgning i samtaler og beskeder
- [x] Hits markeres i samtalen, og man kan hoppe til forrige og næste hit
- [x] Nyt udseende: egen titellinje, billede øverst i samtalen, dato mellem dagene og menu med "..."
- [x] Forbindelsesstatus og hjælp, når Phone Link blokerer
- [x] Par igen fra appen, når parringen er gået i stykker, for eksempel på grund af Phone Link
- [x] Modtagne bobler med tydeligere farve (den blå beholdes)
- [x] Valgt person til venstre med tydeligere baggrund
- [x] Tekststørrelse med Ctrl og +/-, nulstil med Ctrl+0, huskes pr. pc
- [x] Vinduets placering og størrelse huskes pr. pc
- [x] Læst på iPhone fjerner ulæst på pc'en
- [x] Læst på pc'en markeres som læst på iPhone
- [x] Venstre panel kan trækkes i bredden og foldes sammen, huskes pr. pc
- [x] Fastgør personer øverst i listen, sorteret efter navn, med en nål ved mouseover eller højreklik
- [x] "Om iPhoneLink" med versionsnummer og forfattere

**Windows**
- [x] Notifikation med svarfelt
- [x] Enkle notifikationer, når Windows ikke tillader de almindelige, og en knap til at prøve dem
- [x] Bakkeikon, så appen kører videre, når vinduet lukkes
- [x] Antal ulæste i en rød boble på bakkeikonet og på proceslinjen
- [x] Guide til opsætning, kan åbnes igen nederst til venstre
- [x] Guiden åbner selv, første gang appen bruges
- [x] Parring direkte fra appen, med Windows' indstillinger som reserve
- [x] Vælg mellem flere parrede telefoner
- [x] Besked, når Bluetooth er slået fra på pc'en, eller når adgang til kontakter mangler

**Godkendelse**
- [x] Prøvet mod iPhonen: send, modtag, afbryd og genopret midt i en kladde
- [ ] 24 timers drift inkl. dvale, uden tabte eller dobbelte beskeder

## Flere telefoner og Android
**Bygget og afprøvet**
- [x] Samtaler, kontakter, kladder, nåle og kø hører til en bestemt telefon
- [x] Data fra ældre versioner flyttes til iPhonen, med en sikkerhedskopi først (`messages-backup.db`)
- [x] Android: SMS og RCS i begge retninger, også beskeder skrevet på telefonen
- [x] Én forbindelse pr. telefon: Android virker, mens iPhonen er uden for rækkevidde
- [x] Stop og genstart af en telefon uden dobbelte beskeder
- [x] Hele appen med begge telefoner forbundet samtidig
- [x] Vinduet: mærkat på hver samtale, vis én telefon, valg af telefon ved "Ny besked"
- [x] Guiden: tilføj, omdøb og stop en telefon
- [x] Antal ulæste på hver telefons navn
- [x] Fjern en telefon helt med beskeder, kladder og kontakter, også en, der ikke bruges længere
- [x] Beskeder fra en lang pause hentes alle (op til 1000), afprøvet mod en simuleret telefon

**Gruppebeskeder**
- [x] Grupper er deres egne samtaler med afsenderens navn over hver besked, og man kan skrive til hele gruppen
- [x] Android: ældre gruppebeskeder flyttes ud af de private tråde, afprøvet med en rigtig telefon
- [x] iPhone: gruppen findes via notifikationen, og forbindelsen til den oprettes uden hjælp fra brugeren
- [x] Er appen i tvivl om medlemmerne, kan man ikke skrive, før man har valgt dem
- [x] Gruppebeskeder skrevet på iPhonen vises, når en anden telefon i appen er med i samme gruppe (den modtager dem). Mangler prøve med de rigtige telefoner
- [ ] Modtage og sende i en gruppe fra selve appen med begge telefoner
- [x] Se, hvor modtagerne ser en gruppebesked sendt fra Android: den lander uden for RCS-gruppen, så appen advarer over skrivefeltet
- [ ] Se, hvad iPhonen skriver ved større grupper og grupper med navn
- [ ] Starte en ny gruppe fra pc'en

**Mangler**
- [ ] Hente mere end 100 nye beskeder fra en rigtig Android-telefon
- [ ] Sende fra appen via begge telefoner
- [ ] Parre en Android-telefon direkte fra guiden
- [ ] Android: MMS med billede
- [ ] Hente billeder i MMS fra Android
- [ ] Vurdere, om appen skal have et nyt navn

## Fase 2: Opkald og notifikationer
- [ ] Notifikationer fra alle apps
- [ ] Foretage og modtage opkald

## Fase 3: Billeder og filer
- [ ] Sende filer fra pc til iPhone over Wi-Fi via QR-kode
- [ ] Dele billeder fra iPhone til pc via Genveje
- [ ] Vurdere import af gammel historik fra lokal iPhone-backup
- [ ] Vurdere en rigtig iOS-app

## Fase 4: Udgivelse
- [x] Installationsprogram til den enkelte bruger, uden krav om administrator eller .NET
- [ ] Automatisk start i bakken, kan slås til og fra i guiden og i bakkeikonets menu: bygget, mangler prøve med rigtigt login
- [ ] Afinstallation, der spørger, om beskederne også skal slettes: bygget, spørgsmålet mangler prøve
- [ ] Signering, så Windows ikke advarer ved installation
- [x] Automatiske opdateringer via GitHub med signerede pakker: hent, afvis forfalskede, genstart og installation ved login er afprøvet med en lokal server
- [x] Udgive den første version på GitHub, og se en rigtig opdatering derfra
- [x] Open source under MIT-licensen
- [ ] MSIX-pakke til Microsoft Store
- [ ] Test på flere Bluetooth-adaptere og Windows 10
- [ ] Privatlivspolitik og udgivelse i Microsoft Store

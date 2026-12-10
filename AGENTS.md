# Fiken-hjelper – instruksjoner for kodeagenter

Gjelder alle agenter (Claude Code, Antigravity m.fl.). `CLAUDE.md` importerer denne filen.

## Regler for Fiken
- Appen lager bare **utkast** i Fiken. Den skal aldri sende, fullføre eller bokføre fakturaer.
- Mot kretsens ekte regnskap (det foretaket som brukes til vanlig) er bare **lesing (GET)** lov ved testing.
- Alt som oppretter, endrer eller sletter data (POST/PUT/PATCH/DELETE), testes bare mot et eget testforetak i Fiken.

## Persondata og hemmeligheter
- Ingen persondata eller hemmeligheter i Git: ikke eksportfiler, ikke tokens, ikke lokale innstillinger.
- Testdata skal være syntetiske: oppdiktede navn, `@example.no`, medlemsnumre som 900001.
- Eksempelfiler fra brukeren (f.eks. eksporter fra Min speiding) kan inneholde ekte persondata. De leses bare lokalt og kopieres aldri inn i repoet, tester eller commit-meldinger.

## Arbeidsflyt
- Brukeren jobber fra flere maskiner. Fiken-innloggingen finnes bare på brukerens Windows-maskin, så alt som trenger ekte Fiken-data, må verifiseres der.
- Jobb på en egen branch. Hent `origin/main` jevnlig og rebase før større steg, siden andre maskiner og agenter også committer.
- Commit gjerne lokalt, men **spør før du pusher**.
- Bruk av porter når du kjører appen lokalt:
  - 5066 og 7193 er ofte opptatt av en `dotnet watch` som kjører fra før. Sjekk først, og bruk en annen port (`--urls http://localhost:51xx`).
  - Stopp bare prosesser du selv har startet, og gjør det med eksakt PID, aldri `pkill -f` på mønster.

## Lokal MCP-server (utvikling og worktrees)
- Stabil versjon (fra `main`) publiseres til `%LOCALAPPDATA%\FikenHjelper\mcp` og brukes av hovedutsjekkens lokale oppsett i `.agents/plugins/fiken-hjelper/` (ignorert i Git).
- Worktrees laster test-pluginen automatisk via `.agents/plugins.json`, som peker til `~/.fiken-hjelper/plugins`. Denne skal peke på testforetaket (`Mcp__CompanySlug`) og en egen utviklingsmappe `%LOCALAPPDATA%\FikenHjelper\mcp-dev`, slik at testing i worktrees aldri påvirker `main`-installasjonen eller ekte regnskap.
- For å teste nye MCP-endringer i Antigravity fra en worktree uten å røre `mcp\`:
  `dotnet publish src/FikenHjelper.Mcp -c Release -o "$env:LOCALAPPDATA\FikenHjelper\mcp-dev"`
- Trenger du å teste en spesifikk branch helt isolert fra andre worktrees, kan du legge en lokal (Git-ignorert) overstyring i `<worktree>\.agents\plugins\fiken-hjelper\mcp_config.json` som peker rett på worktreens bygde binær (`src\FikenHjelper.Mcp\bin\Debug\net11.0\FikenHjelper.Mcp.exe`) med `Mcp__CompanySlug` satt til testforetaket.
- For rask isolert testing uten å laste inn klienten på nytt, bruk MCP Inspector mot Debug-bygget med `Mcp__CompanySlug` satt til testforetaket.
- Hvis `FikenHjelper.Mcp.exe` allerede kjører når du skal oppdatere `mcp\` eller `mcp-dev\`, ikke drep en prosess du ikke selv startet – flytt heller eksisterende filer til en midlertidig backup-mappe på samme volum før kopiering, og gi beskjed om at MCP-serveren må lastes inn på nytt.
- Bruk en kort servernøkkel i `mcp_config.json` (f.eks. `"mcp"` i stedet for å gjenta `"fiken-hjelper"`), siden Antigravity prefikser plugin-verktøy som `mcp_<plugin>_<server>_<tool>` og klienter håndhever en grense på 64 tegn for fulle verktøynavn.

## Valg av løsninger
- Bruk modne, aktivt vedlikeholdte open source-pakker med åpen lisens framfor å skrive egne parsere eller infrastruktur. Eksempler: CsvHelper for CSV, ClosedXML for Excel, MudBlazor for UI-komponenter. Skriv bare den tynne limkoden rundt.
- Brukergrensesnitt, feilmeldinger og dokumentasjon skrives på norsk bokmål.
- Kjør `dotnet build`, `dotnet test tests/FikenHjelper.Tests` og `dotnet format --verify-no-changes` før commit. `dotnet test` på hele løsningen tar også med ende-til-ende-testene, som krever Chromium (installasjon står i README). Kjør dem som eget steg (`dotnet test tests/FikenHjelper.E2ETests`) når du endrer UI. CI (`.github/workflows/ci.yml`) kjører bygg, formatering og enhetstester i jobben «Bygg og test» og ende-til-ende-testene i en egen jobb, på alle PR-er mot `main`. Bygget feiler på kompilatoradvarsler.
- Git-hooks (Husky.Net, `.husky/`) installeres ved første `dotnet build`. `pre-commit` sjekker staged filer for hemmeligheter med gitleaks og kjører `dotnet format` på endrede `.cs`-filer. `pre-push` sjekker commits som ikke er pushet med gitleaks. gitleaks må være installert (`winget install --id Gitleaks.Gitleaks -e` / `brew install gitleaks`).
- Ikke hopp over hookene med `--no-verify`. Stopper gitleaks på noe som er falsk alarm, spør brukeren før det legges i `.gitleaksignore`.

## Eksportfiler fra Min speiding
Disse konvensjonene går ikke fram av kolonnenavnene:
- Tomme felt eksporteres ofte som `-`, f.eks. `Avmeldingsdato` = `-` for deltakere som ikke er avmeldt.
- Filene er kommaseparerte, alle felt står i anførselstegn, og kodingen er UTF-8 uten BOM.
- Individuell eksport (`<Arrangement>, <Krets>, Deltaker - deltakere.csv`):
  - Det finnes to kolonner som begge heter `E-post`.
  - `Deltakeravgift` står som `<Navn>: <beløp>`, f.eks. `Lederkurs: 700.00`.
  - `Totalbeløp` er et rent tall.
  - Svar på påmeldingsskjemaet kommer som kolonner med navn `<Skjema> - <Spørsmål>`, f.eks. `Generelt - Mobilnummer`. De varierer per arrangement og trengs ikke i appen.
- Gruppe-/fullrapport (`projectParticipantsReportFull_*.csv`):
  - `Antall` inneholder et beløp (`0,00`), ikke et antall plasser.
  - `Bekreftet` inneholder tidspunktet for bekreftelsen (`2026-11-15 06:15`), ikke Ja/Nei.
  - `Til stede` blir `Nei` når deltakeren sjekkes ut. Etter arrangementet har derfor nesten alle `Nei` der. Bruk `Innsjekket` for å avgjøre om noen faktisk møtte opp.
- Begge eksportene inneholder sensitive kolonner (fødselsdato, adresse, telefon, foresattes kontaktinfo, politiattest). Ikke ta dem med videre i appen uten at det trengs.

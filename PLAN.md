# Fiken-hjelper – Plan og veikart

Verktøysamling i **.NET 11** for regnskapsfører/kasserer i **Romsdal og Nordmøre krets (Norges speiderforbund)**.

## Arkitektur og grunnprinsipper

```
FikenHjelper.slnx
├── src/FikenHjelper.Core             # Fiken API v2-klient, Min speiding-klient, fakturamotor, senere import/budsjett
├── src/FikenHjelper.Web              # Blazor Web App (global Interactive Server, se `src/FikenHjelper.Web/AGENTS.md`) – UI for import, forhåndsvisning og rapporter
├── src/FikenHjelper.Mcp              # (Fase 4) C# MCP-server for AI-assistert bilagsbehandling og analyse
├── src/FikenHjelper.AppHost          # (Fase 5) .NET Aspire AppHost for felles oppstart og Aspire Dashboard
├── src/FikenHjelper.ServiceDefaults  # (Fase 5) Felles OpenTelemetry, helsesjekker og tjenesteoppdagelse
├── tests/FikenHjelper.Tests          # xUnit-tester for parsing, kundematching, beløp/øre, rate-limiting
└── tests/FikenHjelper.E2ETests       # Ende-til-ende-tester med Playwright mot appen og en falsk Fiken
```

### Faste sikkerhetsregler
1. **Alltid utkast først:** Verktøyene oppretter kun *fakturautkast* og *kjøpsutkast* i Fiken. Selve utsendingen og bankutbetalingen skjer manuelt etter kontroll i Fiken.
2. **Ingen hemmeligheter i Git:** API-nøkler (Fiken og Min speiding) lagres lokalt via `dotnet user-secrets` eller i `%LocalAppData%\FikenHjelper\`, aldri i kode eller appsettings som sjekkes inn.
3. **Ikke MVA-pliktig:** Alle fakturalinjer fra kretsen opprettes med `vatType = "OUTSIDE"` (Fiken krever `OUTSIDE` for foretak som ikke er MVA-registrert).
4. **Fiken API-begrensning:** Fiken tillater maks **1 samtidig spørring** og maks **4 kall per sekund**. All kommunikasjon går gjennom `FikenRateLimitHandler` som serialiserer forespørsler med `SemaphoreSlim(1, 1)` og minst 260 ms mellomrom.
5. **Testforetak støttes:** Alt kan kobles mot et gratis testforetak i Fiken før man kjører mot kretsens ekte regnskap.

### UI og komponentbibliotek
- For Fase 1 ble det laget en enkel egen `SearchableSelect`-komponent uten ekstra pakkeavhengigheter for å komme raskt i mål.
- **Valgt bibliotek: MudBlazor (MIT).** Vurdert mot Radzen.Blazor og Microsoft Fluent UI Blazor. MudBlazor ble valgt for bredde, dokumentasjon og ren C#-API (`MudDataGrid`, `MudSelect`/`MudAutocomplete`, dialoger, snackbar, tema).
  - Appen bruker global Interactive Server (`@rendermode` på `<Routes />` og `<HeadOutlet />` i `App.razor`; `/Error` er unntatt med `[ExcludeFromInteractiveRouting]`). MudBlazor-providerne ligger i `Components/Shared/MudRootProviders.razor` og `MudOverlayProviders.razor` og legges inn én gang i `MainLayout`, bare for interaktive ruter.
  - Temaet bruker appens grønne farger. Bootstrap finnes fortsatt for eldre sider.
  - Fase 3-sidene er bygget med MudBlazor. `SearchableSelect` og håndskrevne tabeller i Fase 1 kan byttes ut gradvis.
- Grafer er ikke prioritert nå. Til årsmøtet lages presentasjonen fortsatt i Word/Google Docs, så eksporten må gi tall som er enkle å lime inn der.

### Oppfølging etter global interaktivitet (#61)
#61 flyttet MudBlazor-providerne og feilgrensen (`ErrorBoundary`) inn i `MainLayout` og ga 16 px tekst på alle sider, men punktene nedenfor ble avtalt og står igjen.

- **E2E-test av feilgrensen (viktigst):** Testen skal bruke en feil som oppstår mens appen kjører, for eksempel fra den falske Fiken-klienten. Den skal sjekke at «Noe gikk galt» vises, at «Prøv igjen» virker, og at feilen forsvinner ved navigasjon til en annen side.
- **E2E-tester for providerne:**
  - slettesnackbaren på `/tilskudd`
  - at dialogen lukkes når man trykker Tilbake
  - navigasjon fram og tilbake mellom sider med og uten MudBlazor
- **BudgetSetup:** Synlige «Angre»-snackbarer bør fjernes når endringene forkastes (`discardGeneration++`).
- **Småting som fantes fra før:**
  - Den grønne bakgrunnen i sidemenyen slutter ved bunnen av vinduet på lange sider.
  - `GrantEdit` og `QualityCheck` har ubrukte `@using`.
- **Bevisst droppet, så det ikke foreslås på nytt:**
  - Automatisk pause av kretsen og `RequestCircuitPauseAsync`.
  - `CloseAfterNavigation` og `ClearAfterNavigation` på snackbarer. BudgetSetup bruker `?year=`, og endringer i query-strengen ville også lukket dem.
  - `prerender:false`.
  - `[PersistentState]` foreløpig.

---

## Fase 1 – Arrangementsfakturering via Min speiding API *(Implementert)*
**Mål:** Hente påmeldte fra et arrangement i `min.speiding.no`, beregne priser per rolle/kategori og opprette fakturautkast i Fiken.

- **Kilde (`min.speiding.no/api`) og autentisering:**
  - Separate API-nøkler per Min speiding-endepunkt (`GET /project/get/participants` + valgfri `GET /project/get/questions`) med HTTP Basic auth (`projectId:apiKey`), med lokal lagring per arrangement.
  - Fiken **OAuth2 + PKCE**-innlogging (med personlig API-nøkkel som fallback).
  - Robust JSON-parsing som håndterer PHP-særegenheter (tomme lister `[]` i stedet for `{}` på objekter/oppslag, streng/tall/liste på spørsmålssvar, ekstra norske felter via `JsonExtensionData`).
- **Regler, prising og filtrering:**
  - Samlefaktura per speidergruppe (standard) – valgfritt med én linje per deltaker eller sammendrag per priskategori – eller enkeltfaktura per deltaker.
  - Auto-forslag av pris fra `labels.project_fee` (f.eks. *Speider 450 kr*, *Leder 250 kr*) med redigerbare priser per kategori og overstyring/ekskludering per enkeltperson.
  - Filter for avmeldte, gratis (`0 kr`), bekreftede og oppmøtte, samt mulighet til å ekskludere hele priskategorier (f.eks. `Stab`) uten tomme fakturautkast.
  - Valg av speidergruppe per deltaker dersom en deltaker er medlem i flere grupper (eller ved manuell overstyring).
  - Avkrysning for **«Dekkes av kretsen»** per deltaker: trekkes ut av gruppefakturaene og vises i egen oppsummeringstabell og kopierbar tekstoversikt.
- **Kundematching, søk og Fiken-utkast:**
  - Søkbare nedtrekkslister (`SearchableSelect`) for Fiken-kunde, prosjekt og inntektskonto.
  - Automatisk matching mot kunder i Fiken (lagrede koblinger → eksakt navn → normalisert gruppenavn → e-post → forslag).
  - Lagrede gruppe-til-kunde-koblinger i `%LocalAppData%\FikenHjelper\mappings.json` og automatisk lokal lagring av arbeidsutkast/deltakervalg per arrangement i `%LocalAppData%\FikenHjelper\drafts\`.
  - Mulighet til å opprette manglende kunde i Fiken direkte fra forhåndsvisningen.
  - Valgfritt ordrenummer (`orderReference`, sendes kun når utfylt) med varsel ved duplikat mot eksisterende fakturautkast i Fiken.
  - Sekvensiell opprettelse av `POST /companies/{slug}/invoices/drafts` med `vatType: "OUTSIDE"`.

---

## Fase 2 – Fleksibel CSV/XLSX-import for arrangementer *(Delvis implementert: Core/CSV ferdig, UI og XLSX gjenstår)*
**Mål:** Håndtere arrangementer som ikke bruker API-et, eller der man heller vil bruke eksportfilen fra Min speiding (Spond o.l. kan komme senere).

- **Implementert i Core (`FikenHjelper.Core/Import/`, branch `fase2-import`):**
  - `CsvTableReader`: parsing med **CsvHelper** (33.1.0). Egen kode bare for koding (UTF-8 med/uten BOM, ellers Windows-1252) og valg av skilletegn `;`/`,`/tab ut fra konsistent kolonneantall. Like overskrifter gjøres unike («E-post (2)»), og et anførselstegn som ikke lukkes gir feil i stedet for stille datatap.
  - `ImportProfileSuggester`: automatisk kolonnemapping for begge Min speiding-eksportene (individuell «… Deltaker - deltakere.csv» og gruppe-/fullrapport `projectParticipantsReportFull_*.csv`), valg av beste lagrede profil og forslag til arrangementsnavn fra filnavnet.
  - `ParticipantImportMapper`: produserer samme `MinSpeidingEventLoadResult` som API-et, så prising, kundematching, forhåndsvisning og utkast gjenbrukes uendret. Stabile deltakernøkler (medlemsnummer eller hash), Min speidings «-» regnes som tomt felt, avmeldt via Avmeldingsdato/statusverdier, Bekreftet (Ja/Nei eller tidspunkt)/Til stede/Innsjekket, «Antall» i fullrapporten tolkes som beløp (inneholder f.eks. «0,00»), avgift som «Lederkurs: 700.00» gir pris, en egen antall-kolonne («Antall plasser») gir flere deltakere (totalbeløp fordeles), oppsplitting av kategorier med ulike beløp. Svar på påmeldingsskjemaet («Generelt - …») varierer per arrangement og tas ikke med automatisk; bare kommentarfelt blir svar.
  - `JsonImportProfileStore`: navngitte importprofiler (kun kolonnenavn og regler, ingen persondata) i `%LocalAppData%\FikenHjelper\import-profiles.json`.
  - Tester med kun syntetiske data (`ImportTests.cs`, `ImportTestData.cs`).
- **Gjenstår (etter at `fase3-budsjett` med MudBlazor/ClosedXML er merget):**
  - `.xlsx`-leser via ClosedXML, med `RemoveInvalidRelationships` flyttet til en felles `XlsxSanitizer`.
  - UI på «Arrangementsfakturering»: kildevalg *Min speiding API | Fil (CSV/XLSX)*, opplasting (`MudFileUpload`), kolonnemapping, lagring av profiler, forhåndsvisning med advarsler og «Bruk deltakerne» → `ApplyLoadedEventAsync`. Arbeidsutkast lagres per arrangement med nøkkel `import:<arrangementsnavn>`.
  - Registrering av `IImportProfileStore` i `Program.cs`.

---

## Fase 3 – Budsjett- og prosjektrapporter (Intensjonsbudsjett) *(Under arbeid i branch `fase3-budsjett`)*
**Mål:** Sammenligne kretsens intensjonsbudsjett/resultatbudsjett mot faktiske bokførte tall i Fiken, der én budsjettpost kan være koblet til ett eller flere Fiken-prosjekter.

- **Budsjett-oppsett (lokal konfigurasjon + UI-redigering):**
  - Årsbudsjett med poster/kategorier (navn, budsjettert inntekt, budsjettert kostnad).
  - Hver budsjettpost kobles til **ett eller flere prosjekter** (`projectId` / prosjektnummer) i Fiken, samt valgfritt kontointervall (f.eks. 3xxx inntekter, 4xxx–7xxx kostnader).
- **Datainnhenting fra Fiken API v2:**
  - Hente `projects`, `accounts`, `transactions` / `journalEntries` (og åpne salg/kjøp) for valgt periode/år.
  - Aggregere faktisk regnskap per prosjekt og konto tilbake til hver budsjettpost.
- **Kontroll mot feilføringer:**
  - Egen varselliste for **ufordelte bilag** (bokføringer på relevante resultatkonti uten prosjekt) og **prosjekter i Fiken som ikke er koblet til noen budsjettpost** – så ingenting faller mellom stolene før styremøte eller kretsting.
  - *Senere utvidelse i appen:* Detektering og oppfølging av **forfalte ubetalte salg/kjøp** og **posteringer på prosjekter etter sluttdato** (samme kontroller som i MCP-en) direkte i web-UI-et med enkel oppfølgingsliste.
- **Visning og eksport:**
  - Oversiktlig rapporttabell i Blazor UI med budsjett, hittil i år, avvik i kr og %, samt drill-down ned til enkeltbilag per budsjettpost.
  - Eksport til ferdig formatert **Excel-fil (`.xlsx`)** med tre faner: *Budsjettoversikt*, *Kontroll (ufordelte/ukoblede)* og *Bilagsdetaljer*.

**Status for første versjon:**
- Fiken: `journalEntries` hentes per år (dato fra/til). Hver posteringslinje har `account` og `projectId`. Regnskap per prosjekt = −(sum av linjer på konto 3000–8799). 88xx/89xx holdes utenfor så årsavslutningen ikke nuller resultatet. *Verifisert mot ekte Fiken-data (24.11.2026): fortegnet stemmer, 2025 gir 50 254,29 på øret, og alle prosjektsummer stemmer med regnearket. Regelen ligger i `BudgetReportBuilder.TryGetResultAmount`/`PrimaryProjectId` og gjenbrukes av Fase 4.*
- Budsjett lagres i `budgets.json` i datamappen. En post har ett felt for beløp (inntekt positiv, kostnad negativ), Fiken-prosjekter per år og eventuelt manuelt regnskapstall (for år før prosjekter ble brukt i Fiken, f.eks. 2024).
- Import fra Google Sheets-arket «Sammenstilling av budsjett og regnskap» (.xlsx): oversiktsarket gir poster og beløp, arkene «Regnskap ÅÅÅÅ» gir prosjektkoblinger (navn matches mot Fiken-prosjekter). Pivotene fra Google Sheets har ugyldige relasjoner som ryddes bort før lesing.
- Sider: `/budsjett` (flere år side om side, utvidbare rader per prosjekt, kontroll per år) og `/budsjett/oppsett` (redigering, kopier fra forrige år, import).
- Eksport: `/budsjett/eksport?year=ÅÅÅÅ&years=N` med fanene *Budsjettoversikt*, *Prosjekter* og *Kontroll*.
- Importen matcher prosjekter på navn. Omdøpte prosjekter (f.eks. «Kretsbannerkonkurranse» → «Kretskonkurranse» i Fiken) får forslag som bekreftes i forhåndsvisningen.
- Gjenstår: drill-down til enkeltbilag, eventuelt kopiering av tabellen til Word/Docs, og på sikt direkte kobling mot Google Sheets-arket.

**Neste forbedringer (fra brukertest og verifisering 24.11.2026):**
- **Prosjekt fordelt på flere budsjettposter:** Et prosjekt skal kunne kobles til flere poster, med en fordelingsnøkkel (f.eks. prosent eller faste beløp) som deler prosjektets resultat mellom postene. Summen av fordelingen må gå opp i 100 %. Kontrollen for «prosjekt koblet til flere poster» blir da en kontroll av at nøkkelen er satt og går opp. Gjelder rapport, eksport og import.
  - *Status (branch `fase3-fordeling`):* Prosent per prosjekt og post i `projectShares` ved siden av `projectIds` i `budgets.json`. Gamle filer leses uendret, og eldre versjoner ignorerer feltet.
    - Rapporten fordeler prosjektets resultat etter andelene, avrundet til øre, og den siste posten får resten. Er prosjektet bare koblet til én post, teller det helt.
    - Kontrollen «ugyldig fordeling» (også i MCP og avviksfunn) slår ut når andeler mangler eller ikke summerer til 100 %.
    - Redigering: «Fordel …» i fanen «Prosjekter → poster». Import regner ut andelene fra kolonnen «Sum» når samme prosjekt står på flere poster i «Regnskap ÅÅÅÅ».
    - Eksport: fanen *Prosjekter* har kolonnene «Andel» og «Prosjektet totalt».
    - `explain_project_variance` vekter beløpene med postens andel.
- **Mer oversiktlig kobling i «Rediger budsjett»:** Med mange prosjekter er nedtrekkslisten tung å bruke. Vurder f.eks. søk/filter, skjule avsluttede og allerede koblede prosjekter, eller en egen visning med prosjekter i én kolonne og budsjettpost i en annen.
- **Foreslå prosjekter etter navn:** Prosjekter som matcher eller nesten matcher budsjettpostens navn, og som ikke er koblet ennå, legges øverst i listen. Samme likhetsmatching brukes i importen: når et navn ikke finnes eksakt (f.eks. «Kretsbannerkonkurranse» → «Kretskonkurranse»), foreslås nærmeste prosjekt i stedet for bare en advarsel.
- *Status (branch `fase3-kobling`):* Forslag etter navn og ny kobling er laget, fordelingsnøkkel kommer i egen PR.
  - Likhet: `ProjectNameMatcher` med `Fuzz.WeightedRatio` fra Raffinert.FuzzySharp (små bokstaver, uten tegnsetting, årstall beholdes). Forslag fra likhet 60, sikkert forslag fra 91 med 5 poengs avstand til nest beste. Fjorårets kobling (post med samme navn) går foran likhet.
  - «Rediger budsjett»: velger per post med søk, forslag øverst, og prosjekter koblet til andre poster og avsluttede uten posteringer skjult. Ny fane «Prosjekter → poster» viser prosjekter med posteringer i året, med forslag til post og «Godta sikre forslag».
  - Import: navn uten eksakt treff gir forslag som må hukes av før de kobles. Sikre forslag er huket av på forhånd.
  - Gjenstår: justere grensene mot ekte prosjektnavn på Windows-maskinen.

---

## Fase 4 – MCP-server for AI-chat (`FikenHjelper.Mcp`) *(Implementert i branch `fase4-mcp`, ikke testet mot Fiken ennå)*
**Mål:** Gjøre daglige skjønnsoppgaver mye raskere via AI-chat (Claude Desktop, VS Code, Antigravity m.fl.) basert på den offisielle C#-SDK-en `ModelContextProtocol`.

- **Hovedflyt: Innkommende fakturaer (velge konto + fordele på prosjekt):**
  - `list_inbox_documents` / `list_ehf_documents`: Hente ubehandlede bilag fra Fikens innboks og EHF-mottak.
  - `suggest_accounting_and_projects`: Slå opp leverandørens tidligere kjøp i Fiken (`GET /purchases`), aktiv kontoplan og aktive prosjekter, slik at AI-en kan foreslå riktig kostnadskonto og eventuell fordeling på flere prosjekter.
  - `create_purchase_draft`: Opprette `POST /purchases/drafts` med vedlegg koblet fra innboksen og tydelig prosjektfordeling per linje (alltid som **utkast**, aldri direkte bokført eller betalt).
- **Andre nyttige MCP-verktøy:**
  - `get_budget_status` / `explain_project_variance`: Hente tall fra Fase 3 slik at AI-en kan forklare avvik og skrive korte oppsummeringer til styremøtet.
  - `find_accounting_anomalies`: Finne bilag uten prosjektkode, ubetalte fakturaer eller manglende vedlegg.
  - `get_grant_status` *(lagt til i Fase 7)*: Status for søknader og tilskudd (bare lesing).
  - `get_bank_reconciliation` og `reconcile_bank_statement`: Bankavstemming (kun lesing) – banksaldo (`GET /bankBalances`) mot bokført saldo på `1920:*` (`GET /accountBalances`) med siste bokførte bevegelse per konto, samt lesing av lokal nettbank-kontoutskrift (`.csv`/`.xlsx`) for å finne uførete banktransaksjoner og foreslå match mot åpne salgsfakturaer, salg og kjøp.

**Status for første versjon:**
- **Serveren:**
  - Konsollapp over stdio med `ModelContextProtocol` 2.4.0.
  - 15 verktøy (16 med `get_grant_status` fra Fase 7) og 2 prompter (`behandle_innboks`, `styremote_oppsummering`).
  - Bruker samme `config.json`, innlogging og user-secrets som Web. Oppsett av klientene står i README.
- **Fiken-klienten:** `IFikenPurchasingClient`, implementert som partial i `FikenClient`, dekker innboks, EHF, kjøp, salg, kjøpsutkast, vedlegg, kontoer og leverandører. Nedlasting av bilag sender bare bearer-token til https-adresser hos fiken.no.
- **Sikringer:**
  - Bare kjøpsutkast (`cash=false`, `paid=false`). Bokføring og betaling finnes ikke i koden.
  - To steg: `preview_purchase_draft` gir et engangstoken (15 min), og `create_purchase_draft` tar bare tokenet.
  - Skriving er bare tillatt i testforetak eller i slugs listet i `Mcp__AllowDraftsForCompany`.
  - Bekreftelse via MCP-elicitation (dialog fra serveren, ikke via modellen) før opprettelse og vedlegg. I ekte foretak kreves elicitation, med mindre `Mcp__AllowDraftsWithoutElicitation=true`. Bilagets status sjekkes på nytt før opprettelse.
  - Validering: konto i kontoplanen (balanse- og inntektskonto avvises), prosjekt finnes, øre-avrunding, sum mot EHF, leverandør mot EHF, duplikat på fakturanummer, kreditnota, valuta og MVA-type.
- **Web og Mcp samtidig:**
  - Låsfiler i datamappen: `fiken-oauth.lock` hindrer at to prosesser fornyer token samtidig, og `fiken-api.lock` gir 1 kall om gangen og 260 ms mellomrom.
  - `config.lock` beskytter lese-endre-skrive av `config.json`.
  - Endringen ligger også i egen branch `kryssprosess-las` (PR mot `main`).
- **Analyse:**
  - `ProjectVarianceExplainer` og `AnomalyFinder` bruker Fase 3-hjelperne `BudgetReportBuilder.TryGetResultAmount` og `PrimaryProjectId`, så fortegnet finnes ett sted.
  - Fortegnsregelen er verifisert mot ekte Fiken-data i Fase 3-tråden (2025 stemmer på øret).
- **Kjøpsutkast og prosjekt (verifisert mot testforetak 07.12.2026, PR #45):**
  - Fiken API v2 (`POST`/`PUT /purchases/drafts`) ignorerer `lines[].projectId` når toppnivå `projectId` mangler (selv om OpenAPI-specen dokumenterer begge) og avviser spesialverdier som `-1`/`0` med `404`.
  - Appen sender derfor toppnivå `projectId` når alle linjer deler prosjekt, og oppretter utkast uten prosjekt med tydelig advarsel når linjene har ulike prosjekter (slik at fordeling per linje gjøres i Fiken). `list_purchase_drafts` leser både toppnivå `project` og `lines[].project`.
- **Gjenstår:**
  - **Oppdatere eksisterende kjøpsutkast:** Mulighet til å oppdatere et eksisterende kjøpsutkast i Fiken (`PUT /companies/{slug}/purchases/drafts/{draftId}`, med forhåndsvisning og bekreftelse på samme måte som ved opprettelse), slik at linjer, konto, prosjekt, leverandør og datoer kan endres på et utkast uten å måtte slette det og opprette på nytt.
  - Test hele flyten mot testforetak på Windows-maskinen. Kontroller MVA-type (`NONE`, netto = brutto) på kjøpsutkast, og fiks vedleggsopplasting: test mot Fiken 30.11.2026 viste at `POST .../purchases/drafts/{draftId}/attachments?inboxDocumentId=...` uten body gir `HTTP 415 Content-Type 'null' is not supported` (Fiken krever trolig `multipart/form-data` eller eksplisitt `Content-Type` / filinnhold).
  - **Støtte flere vedlegg på samme kjøpsutkast:** Et bilag består ofte av flere innboksvedlegg (f.eks. flere flybilletter + kursfakturaer til én samlet refusjon). `preview_purchase_draft` / `create_purchase_draft` bør støtte en liste av vedlegg (`inboxDocumentIds` / `ehfDocumentId`) som lastes opp/knyttes én etter én i etterkant etter at utkastet er opprettet, i tillegg til `attach_document_to_purchase_draft` for å legge til flere vedlegg på et eksisterende utkast.
  - EHF-stien er bare testet med falske data, fordi testforetak trolig ikke kan motta EHF.
  - Kreditnotaer og opprettelse av nye leverandører støttes ikke (bevisst).
  - **Kontrollere oppgjør, motregning og balanse-/reskontroposteringer:** Leseverktøy i MCP-en for å inspisere enkeltbilag med alle posteringslinjer (inkludert `1500`/`2400`/`1920`), betalinger og motregning mellom salg og kjøp på samme kontakt (f.eks. når en speidergruppe både får arrangørutbetaling og deltagerfaktura), slik at man kan verifisere at motregning og bankavstemming er ført riktig i Fiken.
  - **Foretak uten prosjektmodul (lav prioritet):** Håndtere `HTTP 402` fra `GET /projects` som tom prosjektliste i `preview_purchase_draft` og `suggest_accounting_and_projects`, så verktøyene kan brukes også på Fiken-foretak uten aktivert prosjektmodul (ikke nødvendig for kretsen).
  - HTTP-transport kommer i Fase 5.

---

## Fase 5 – .NET Aspire-støtte (Orkestrering og telemetri) *(Implementert)*
**Mål:** Enkel lokal oppstart med én kommando, samlet logging/tracing av API-kall mot Fiken og Min speiding, og felles helsesjekker når løsningen vokser med både `Web` og `Mcp`.

- **`FikenHjelper.AppHost`:**
  - Orkestrerer `FikenHjelper.Web` (og senere `FikenHjelper.Mcp` ved HTTP/SSE-transport) slik at alt kan startes samlet med `dotnet run --project src/FikenHjelper.AppHost`.
  - Gir **Aspire Dashboard** lokalt med sanntidslogger, strukturerte traces og oversikt over alle HTTP-kall mot `api.fiken.no` og `min.speiding.no`.
  - Håndterer hemmeligheter trygt med Aspire-parametere (`secret: true`) koblet mot lokal `user-secrets` (f.eks. `Fiken:ApiToken`), slik at hemmeligheter aldri havner i Git.
- **`FikenHjelper.ServiceDefaults`:**
  - Legger til standard **OpenTelemetry** (tracing, metrikker og logger), helsesjekk-endepunkter (`/health` og `/alive`) og tjenesteoppdagelse (`AddServiceDiscovery`).
  - **Viktig om Fiken-klienten:** `FikenClient` beholder sin egen sekvensielle `FikenRateLimitHandler` (maks 1 samtidig kall / 260 ms mellomrom) og bruker *ikke* standard `AddStandardResilienceHandler` med parallelle/aggressive retries som kan bryte Fikens rate-limit-regler.
- **Status (november 2026):**
  - Aspire **17.0.0** (`Aspire.Hosting.AppHost` + `Aspire.Hosting.Dotnet`, vanlig `Microsoft.NET.Sdk`) – ingen workload/templates nødvendig på Windows eller Linux; DCP, dashboard og Aspire-CLI hentes som NuGet-pakker.
  - AppHost legger til web-appen med `AddDotnetProject` og launch-profil `https`, med `IsProxied = false` slik at appen lytter direkte på 5066/7193 og OAuth-redirect-URI-ene er uendret. AppHost har `https`- og `http`-profil (sistnevnte for Linux uten klarert dev-sertifikat).
  - Fiken-hemmeligheter (`fiken-client-id`, `fiken-client-secret`, `fiken-api-token`) er *valgfrie* secret-parametere – de kobles bare til når de finnes i AppHost sine user-secrets.
  - ServiceDefaults refererer ikke `Microsoft.Extensions.Http.Resilience`; `ConfigureHttpClientDefaults` legger kun på tjenesteoppdagelse. Fiken-registreringen er flyttet til `AddFikenApiClient()` i Core (gjenbrukes av Fase 4).
  - Aspire slår av query-redigering i telemetri; ServiceDefaults redigerer likevel alltid `url.query` på innkommende forespørsler (OAuth `code`/`state`).
  - Tester (`ServiceDefaultsFikenTests`, `ServiceDefaultsTelemetryTests`): med ServiceDefaults aktivert gir 503 nøyaktig ett kall, 429 gir kun FikenRateLimitHandler sine egne retries, parallelle kall serialiseres med ≥260 ms mellomrom, og query-strenger lekker ikke til traces.
  - Gjenstår: verifisere Fiken-kall i dashboardet på maskin med Fiken-innlogging; legge til `FikenHjelper.Mcp` i AppHost når Fase 4 får HTTP-transport.

---

## Fase 6 – Idébank for videre utvidelser *(Prioritert; kvalitetssjekk v1 implementert)*
**Mål:** Små verktøy som sparer kassereren tid før styremøter, årsoppgjør og tilskuddssøknader, uten å gjøre det samme som Fase 2–5.

**Funn i Fiken API v2 som styrer prioriteringen:**
- API-et har ingen kontoutskrift eller banktransaksjoner, bare saldo per bankkonto (`GET /bankBalances`) og bokført saldo per konto (`GET /accountBalances`) – verifisert på nytt mot `https://api.fiken.no/api/v2/docs/swagger.yaml` 30.12.2026. Bankavstemming på transaksjonsnivå må derfor bygge på eksportfiler (støttet i MCP via `reconcile_bank_statement`).
- Betaling på salg (`POST /sales/{id}/payments`) føres direkte og er ikke et utkast. Avstemming kan derfor bare lage en rapport med forslag.
- Åpne fakturaer, salg og kjøp (`invoices?settled=false`, `sales?settled=false`, `purchases?paid=false`) og ubrukte bilag i innboksen (`inbox?status=unused`) kan hentes bare med lesekall.

**Nyttige muligheter og avvik i Fiken API v2 (gjennomgang av `swagger.yaml` 07.12.2026):**
- **`Idempotency-Key`-header:** Støttes på alle `POST`-kall (unntatt `/products/salesReport`); nøkkel lagres i 1 år per foretak/API-klient og gir opprinnelig `201` + `Location` + `Idempotent-Replayed: true` ved retry etter timeout/nettverksfeil. Aktuelt å legge inn i `FikenClient` for `POST /purchases/drafts`, vedlegg og `POST /invoices/drafts` for å unngå duplikater ved timeout.
- **`X-Request-ID`-header (UUID):** Anbefales av Fiken på alle kall for enklere feilsøking og support.
- **Spec-avvik på kjøpsutkast:** OpenAPI-specen dokumenterer `lines[].projectId` på `draftRequest`, men både `POST` og `PUT /purchases/drafts` ignorerer det uten toppnivå `projectId` (kan meldes til `api@fiken.no`).
- **Ubrukte endepunkter og filtre for videre utvidelser:** `GET /accountBalances` og `GET /bankBalances` (saldo per dato uten å bla gjennom alle posteringer, nyttig i kvalitetssjekken), `GET /purchases/{purchaseId}/accruals` (periodiseringer), `GET /contacts/{contactId}/attachments` (vedlegg på kontakter), samt `status=deleted` og `sortBy=issueDate asc|desc` på `GET /ehf`.

**Prioritert rekkefølge:**
1. **Kvalitetssjekk før styremøte og årsoppgjør** *(først, størrelse S)*
   - v1 (valgt av kasserer): ubetalte kundefakturaer, åpne salg (annet salg) og ubetalte kjøp, med forfalt/åpen per valgt dato, summer og kopierbar tabell for Word/Google Docs.
   - Logikken ligger i `FikenHjelper.Core/QualityCheck` (`QualityCheckService`, `QualityCheckRules`, `QualityCheckTextFormatter`) og bruker bare GET-kall. Salg og kjøp hentes med Fase 4s `IFikenPurchasingClient` og samme modeller (`FikenSale`, `FikenPurchase`).
   - Overlapp med Fase 4: `AnomalyFinder.OverduePurchases`/`OverdueSales` i `find_accounting_anomalies` gjør en enklere variant. Senere kan de bruke `QualityCheckRules`, så kreditsaldoer, valuta og fakturasalg håndteres likt.
   - Siden `/kvalitetssjekk` (MudBlazor) viser sammendrag og tabell per seksjon, lar deg velge «Forfalt per»-dato (i dag eller 31.12 i fjor) uten nye kall til Fiken, og kopierer tabellen som HTML og tekst (blir en ekte tabell i Word og Google Docs) eller som Markdown. Kopiering krever https eller localhost. Safari kan avvise kopiering, fordi klikket går via serveren før utklippstavlen skrives. Da vises en melding.
   - Gjort i Fase 7: tilskudd er en egen seksjon i kvalitetssjekken (frister, brukt mer enn innvilget, ikke mottatt etter 60 dager, kostnader utenfor bruksperioden, ugyldig andelsfordeling, utbetaling som ikke finnes i Fiken).
   - Senere: ubrukte bilag i innboksen, fakturautkast som aldri ble sendt, bank i Fiken mot banksaldo, kontakter med saldo på reskontro selv om alle kjøp og salg er markert som oppgjort (f.eks. rest etter delbetaling som er motregnet mot kundereskontro), og Fase 3s «bilag uten prosjekt» og «prosjekter uten budsjettpost» (gjenbrukes, ikke skrevet på nytt).
   - Kreditsaldoer (overbetaling, kreditnota som ikke er motregnet) vises med egen status og trekkes fra summen. Poster der beløpet ikke kan regnes ut sikkert (fremmed valuta, fakturasalg uten treff), merkes «Sjekk» og holdes utenfor summen.
   - Sammendraget viser kreditsaldo som egen del (antall og sum av negative beløp). Ellers kan «forfalt» bli større enn totalen når en kreditnota ikke er koblet til fakturaen i Fiken (funnet ved test mot ekte Fiken i november 2026).
   - Kjøp uten forfallsdato (vanlig for utlegg og tilskudd til grupper) regnes som forfalt 14 dager etter kjøpsdato, med merknad. Før stod de som «Åpen» for alltid.
   - Tabulatorseparert tekst bruker tall uten tusenskille (`1234,50`), så regneark leser dem som tall. Markdown bruker `1 234,50`.
   - *Begrensning:* listen viser åpne poster og utestående beløp slik de er i Fiken i dag. En post som ble betalt etter valgt dato, kommer ikke med, og delbetalinger etter valgt dato er trukket fra beløpet. Dette må stå tydelig på siden.
2. **Tilskuddsgrunnlag** *(størrelse S–M per ordning)* → *implementert som Fase 7 nedenfor*
   - Aktuelt: fylkeskommunalt tilskudd og kommunale tilskudd eller stiftelser. Frifond og momskompensasjon er ikke aktuelle nå.
   - Bygger på Fase 3s summer per konto og prosjekt og xlsx-eksporten derfra.
3. **Utlegg og reiseregninger fra frivillige** *(størrelse M–L, mest i Fase 4)*
   - Innboks, kontoforslag og kjøpsutkast med vedlegg finnes allerede i MCP-serveren (Fase 4). Fase 6 lager eventuelt bare et enkelt skjema senere, for frivillige som ikke bruker AI-verktøy.
4. **Betalings- og bankavstemming** *(størrelse M, sist)*
   - Kretsen har ikke egen Vipps. Zettle ble brukt på leir sommeren 2026.
   - Første steg uten fil: ubetalte fakturaer per arrangement (orderReference/prosjekt fra Fase 1), som delvis dekkes av kvalitetssjekken.
   - Import av Zettle-eksport når neste leir nærmer seg og filimporten fra Fase 2 finnes.

**Åpne spørsmål:**
- Hvordan føres Zettle-salg i Fiken i dag? Er det ett samlebilag per utbetaling?
- Hvilke kommuner og stiftelser søker kretsen hos, når er fristene, og hvilke tall krever hver søknad eller rapport?
- Hvordan kommer utlegg fra frivillige inn i dag (e-post til Fiken-innboksen, skjema eller papir)?

---

## Testinfrastruktur – ende-til-ende-tester med falsk Fiken *(Implementert, steg 1–5)*
**Mål:** Teste hele flyter i nettleseren (budsjett, prosjektfordeling, fakturautkast) uten innlogging i Fiken og uten testforetak, slik at de kan kjøres på alle maskiner og i CI.

- Erfaring fra QA-runden (PR #23): en enkel falsk `IFikenClient` som registreres etter `AddFikenApiClient()` (siste registrering vinner), pluss `Fiken:CompanySlug`/`Fiken:ApiToken` og en egen `FikenHjelper:DataDirectory`, var nok til å teste fordelingsdialogen manuelt. Startkoden i appen trengte ingen endring.
- **Implementert** (`tests/FikenHjelper.E2ETests`, egen CI-jobb `e2e`):
  - Infrastruktur (steg 1): `FakeFikenClient` (syntetiske data, skrivekall lagres i minnet og logges), `FakeMinSpeidingClient`, `FikenHjelperAppFactory` (ekte Kestrel på tilfeldig port, midlertidig datamappe, utgående HTTP blokkert, serverfeil samlet), Playwright-fixture (én per testklasse, se steg 5) som venter på Blazor-kretsen, `Reset()` mellom tester.
  - Budsjett (steg 2): fordelingsdialogen (punktum og komma, Enter, ugyldig verdi), budsjettoppsett med lagring, angre og advarsel ved ulagrede endringer.
  - Fakturautkast (steg 3): 0 kr utelates, duplikater (utkast i Fiken, med og uten prosjekt, og etter ny innlasting) og demo-sperre.
  - Regresjonstester (steg 4) for to feil fra Fase 7 (PR #40): andelsfeltet på `/tilskudd/{id}` (`DecimalField` med `Adornment`) og avhukingen i prosjektvelgerne for tilskudd og budsjett (`@key`). Testene er kontrollert ved å rulle tilbake rettelsene midlertidig, og feiler da.
- **Kjente punkter:**
  - Rettelsene i PR #51 (global interaktiv ruting så `NavigationLock` virker for lenker i appen, og sperre for ugyldig andel i fordelingsdialogen) ligger nederst i stacken. Testene for dem er slått på, og `GrantEditTests` og røyktester for 404- og feilsiden er lagt til.
  - `/kvalitetssjekk` har ikke egne E2E-tester ennå. Tilskuddssidene er dekket av `GrantEditTests` (ulagrede endringer, navigasjonslås, Excel-eksport) og `GrantProjectTests` (andelsfelt og prosjektvelger).
  - *Bekreftet mot testforetaket (14.12.2026):* `GET /invoices/drafts` returnerer et flatt `projectId` på utkastet, slik `FikenInvoiceDraftSummary` og den falske klienten antar. Fiken godtar også en linje med `unitPrice: 0` i et fakturautkast og beholder den.
- **Kjøretid (steg 5), målt lokalt med 35 tester:**
  - Før: 19 s totalt (3 kjøringer), én app og én nettleser delt av alle klasser, testene etter hverandre. Oppstart av app og Chromium er under 2 s; resten er testene, 0,5 s i snitt og 1,1 s for den tregeste (sum av testtidene 19,2 s). Det er nesten bare sidelasting og Blazor-krets per test, og det finnes ingen faste ventetider (bare en 50 ms-polling i ventingen på kretsen). I CI tok steget «Kjør ende-til-ende-tester» 25 s av jobbens ca. 1 min 30 s. Resten er restore (15 s), bygg (14 s), `setup-dotnet` (8 s) og første Playwright-installasjon med `--with-deps` (30 s, bare uten cache).
  - Endret: hver testklasse har nå egen fixture (`IClassFixture` i `E2ETestBase`) med egen app, datamappe og nettleser, og klassene kjører parallelt (`xunit.runner.json`, `maxParallelThreads` 3). Testene i én klasse kjører fortsatt etter hverandre, og all tilstand (falsk Fiken, `FikenDataCache`, datamappe) hører til appen i klassen, så ingenting deles. I CI mellomlagres også NuGet-pakkene.
  - Etter: 10 s lokalt (alle 35 testene grønne i alle 36 kjøringer, også begrenset til 4 og 3 CPU-kjerner, der det tok 12 og 13 s). Anslag for CI (4 kjerner): test-steget ca. 12 s i stedet for 25 s, og restore ca. 5 s i stedet for 15 s med NuGet-cache, til sammen ca. 20 s kortere jobb.
  - Forkastet: ubegrenset parallellitet (7 s lokalt, men én feil på 22 kjøringer med 3–4 kjerner av 7 samtidige Chromium-instanser; 3 tråder ga ingen feil), en app per test (oppstart per test spiser gevinsten) og flere nettleserkontekster mot samme app (krever at tilstanden i falsk Fiken og datamappen ikke deles).
- Erstatter ikke manuell verifisering mot testforetaket i Fiken på Windows-maskinen. Den falske klienten kjenner ikke Fikens egne valideringer og feilsvar.

---

## Fase 7 – Søknader og tilskudd *(Implementert, steg 1–4. Verifisert mot ekte Fiken 06.12.2026)*
**Mål:** Holde styr på hva kretsen har søkt om, hva som er innvilget, hva som faktisk er utbetalt, og hva pengene er brukt på. Bruken hentes fra Fiken ved at hvert tilskudd kobles til ett eller flere Fiken-prosjekter, på samme måte som budsjettpostene i Fase 3.

**Avgrensning:**
- Bare lesing fra Fiken (`journalEntries`, `projects`, `accounts`). Ingenting skrives til Fiken.
- Søknadsdokumenter lagres ikke i appen. Det holder med en lenke (f.eks. til Google Drive eller søknadsportalen).
- Ingen persondata: tilskuddsgiver er en organisasjon, og kontaktpersoner tas ikke med.

### Datamodell (`FikenHjelper.Core/Grants/`, lagres i `grants.json` i datamappen)
- **`Grant`** (én søknad / ett tilskudd):
  - `Id` (Guid), `Name` (f.eks. «Lederkurs 2027»), `Grantor` (tilskuddsgiver, f.eks. «Møre og Romsdal fylkeskommune»), `Scheme` (ordning, valgfri).
  - `Status`: *Planlagt → Sendt → Innvilget / Delvis innvilget / Avslått / Trukket → Rapportert / Avsluttet*.
  - Datoer: `ApplicationDeadline`, `AppliedDate`, `DecisionDate`, `ReportDeadline`, og bruksperiode `UseFrom`–`UseTo`.
  - Beløp: `AppliedAmount`, `GrantedAmount`.
  - `Kind`: *Prosjekttilskudd* (koblet til Fiken-prosjekter) eller *Driftstilskudd* (uten prosjekt, se under).
  - `ProjectIds` (Fiken-prosjekter pengene skal brukes på) og `ProjectShares`: hvor mange prosent av prosjektets kostnader som regnes mot dette tilskuddet. Et prosjekt kan være finansiert av flere tilskudd.
    - Er prosjektet bare koblet til ett tilskudd, er standarden 100 %.
    - Summen for et prosjekt over alle tilskudd kan være under 100 % (resten er kretsens egen andel), men ikke over. Over 100 % eller manglende andel når prosjektet har flere tilskudd, gir en kontrollmelding, som «ugyldig fordeling» i Fase 3.
  - `AccountRanges` (bare driftstilskudd, valgfritt): kontoer eller kontointervall (f.eks. 6800–6899) der kostnader uten prosjekt regnes som bruk av tilskuddet.
  - `ManualUses` (bare driftstilskudd): manuelle bruk-linjer (dato, beløp, beskrivelse) når bruken ikke kan leses fra Fiken.
  - `Payments`: mottatte utbetalinger. Hver er enten en kobling til en Fiken-postering (`JournalEntryId`) eller en manuell linje (dato, beløp, notat) for utbetalinger før prosjekter ble brukt i Fiken.
  - `Link`, `Notes`.
- `JsonGrantStore` følger mønsteret til `JsonBudgetStore`: atomisk skriving, normalisering ved lesing, og eldre filer leses uendret.

### Beregning (`GrantReportBuilder`, ren logikk med tester)
- **Innvilget:** `GrantedAmount`.
- **Mottatt:** summen av `Payments`. For koblede posteringer brukes beløpet fra Fiken, så tallet alltid stemmer med regnskapet.
- **Brukt (brutto):** kostnader (kostnadskonti 4000–7999 og 8100–8799, med fortegn slik at kreditnota og ompostering reduserer bruken) på de koblede prosjektene i bruksperioden, ganget med tilskuddets andel av hvert prosjekt. Andre inntekter trekkes ikke fra (valgt 26.11.2026; netto kan legges til som eget tall senere). Bruker Fase 3s `TryGetResultAmount` og `PrimaryProjectId`, så fortegnsregelen finnes ett sted. Avrunding til øre skjer én gang per konto (summen per konto avrundes, ikke hvert bilag).
- **Driftstilskudd:** brukt = kostnader i bruksperioden på kontoene i `AccountRanges` (bare posteringer uten prosjekt, så ingenting telles dobbelt med prosjekttilskudd) pluss `ManualUses`. Uten noen av delene vises «brukt» som ikke registrert, ikke som 0.
- **Hva det er brukt på:** kostnadene gruppert per konto (kontonavn fra kontoplanen), med liste over enkeltbilag under hver konto.
- **Andre inntekter på prosjektet** (f.eks. deltakeravgift) vises for seg, fordi tilskuddsgivere ofte vil ha hele prosjektregnskapet.
- **Gjenstår å motta** = innvilget − mottatt. **Ubrukt** = mottatt − brukt (kan bli tilbakebetalingskrav).
- Bruksperioden kan gå over flere år. Posteringer hentes per år via `BudgetReportService.GetJournalEntriesAsync` (som allerede mellomlagrer), og bare årene perioden dekker hentes.

### Forslag til utbetalinger fra Fiken
- Det er usikkert om tilskudd er ført konsekvent på én konto i Fiken. Appen bygger derfor ikke på en fast tilskuddskonto.
- «Finn utbetaling i Fiken» viser inntektsposteringer fra vedtaksdato (eller søknadsdato) og utover:
  - på de koblede prosjektene, og
  - posteringer på kontoer i 34xx (offentlige tilskudd) og 39xx (andre inntekter) uansett prosjekt. Testingen viste at tilskudd og gaver ofte føres på et eget samleprosjekt, ikke på prosjektet pengene brukes på.
- Andre inntektskonti på de koblede prosjektene (f.eks. deltakeravgift) skjules som standard når det finnes forslag på 34xx/39xx, og kan vises med en avkrysningsboks. Dialogen har søkefelt (tekst, konto, bilagsnr, beløp).
- Rangering: samme beløp som innvilget eller resten av det først, deretter tilskuddsgiverens navn i posteringsteksten (likhetsmatching med `ProjectNameMatcher`), deretter 34xx/39xx foran andre inntektskonti, deretter dato. Brukeren huker av, og først da kobles posteringen til tilskuddet.
- En postering kan bare være koblet til ett tilskudd.

### Brukergrensesnitt (MudBlazor, ny menylenke «Tilskudd»)
- **`/tilskudd` – oversikt:** tabell med navn, tilskuddsgiver, status, søkt, innvilget, mottatt, brukt og gjenstår, med summer nederst. Filter på år og status. Frister som nærmer seg (søknad og rapportering innen 30 dager) og passerte frister merkes tydelig.
- **`/tilskudd/{id}` – ett tilskudd:**
  - Skjema for feltene over, med norsk validering (innvilget kan ikke være satt når status er *Avslått* osv.).
  - Prosjektvalg med søk og forslag etter navn, gjenbruk av `ProjectNameMatcher` og velgeren fra «Rediger budsjett».
  - Utbetalinger: koblede Fiken-posteringer og manuelle linjer, og knappen «Finn utbetaling i Fiken».
  - Bruk per konto med utvidbare rader ned til enkeltbilag.
  - «Kopier som tabell» (HTML og tekst, samme løsning som kvalitetssjekken) for å lime inn i rapporten til tilskuddsgiveren.
- **Eksport:** `/tilskudd/eksport?id=…` gir .xlsx (ClosedXML) med fanene *Sammendrag*, *Bruk per konto* og *Bilag*. Oversikten kan også eksporteres med alle tilskudd for et år.

### Kobling til resten av appen *(implementert i steg 4)*
- Budsjettsiden (`/budsjett`): *utsatt.* Noen prosjekter har mange tilskudd, og det er uklart hvordan de skal fordeles i budsjettvisningen (avklart 06.12.2026).
- Kvalitetssjekken: «Rapporteringsfrist nærmer seg/er passert», «Brukt mer enn innvilget», «Innvilget, men ikke mottatt etter 60 dager», «Kostnader på prosjektet utenfor bruksperioden».
- MCP: lesverktøyet `get_grant_status`, så AI-en kan skrive utkast til rapport til tilskuddsgiver eller oppsummering til styremøtet.

### Status
- **Finnes (steg 1–4):**
  - Modell, `JsonGrantStore` (`grants.json` med `grants.lock`), `GrantReportBuilder` og forslag til utbetalinger (PR #24).
  - `/tilskudd` og `/tilskudd/{id}` med prosjektkobling, utbetalinger og bruk per konto (PR #26).
  - Kopier som tabell og Excel-eksport (PR #28).
  - Integrasjon (denne PR-en): seksjonen «Tilskudd» i kvalitetssjekken (`GrantCheckRules`, bruker samme «per dato» som siden) og MCP-verktøyet `get_grant_status` (bare lesing, samme datamappe og lås som Web). Merking på `/budsjett` er utsatt.
  - Testet mot ekte Fiken 06.12.2026 (bare lesing): prosjektvelger, forslag til utbetalinger, bruk per konto, kontooversikt, kopiering inn i Word/Google Docs, Excel med norsk språk, datovalidering, konflikt mellom faner, kvalitetssjekken og `get_grant_status` over stdio. Funnene er rettet i PR #40 (`DecimalField` med `Adornment`, `@key` i prosjektvelgerne, forslag på 34xx/39xx uansett prosjekt).
- **Gjenstår:**
  - Fylle inn frister og vedtaksdato på eksisterende tilskudd, så fristkontrollene i kvalitetssjekken får noe å vise.
  - Tilskudd på budsjettsiden, når det er avklart hvordan prosjekter med mange tilskudd skal vises.
  - Flere ende-til-ende-tester. Delvis dekket: regresjonstester for andelsfeltet og prosjektvelgerne, se «Testinfrastruktur». Gjenstår bl.a. forslag til utbetalinger, bruk per konto og kvalitetssjekken.
  - Kontrollen «Kostnader utenfor bruksperioden» ser bare på årene som hentes for tilskuddet (fra tidligste kjente dato), så kostnader i tidligere år fanges ikke.

### Rekkefølge (én PR per steg)
1. **Core:** modell, `JsonGrantStore`, `GrantReportBuilder` og forslag til utbetalinger. xUnit-tester med syntetiske data (oppdiktede tilskuddsgivere og beløp).
2. **Web:** `/tilskudd` og `/tilskudd/{id}` med prosjektkobling, utbetalinger og bruk per konto.
3. **Rapport:** kopier som tabell og xlsx-eksport.
4. **Integrasjon:** frister og kontroller i kvalitetssjekken og MCP-verktøyet (merking på budsjettsiden utsatt).

Hjelp til å rydde: steg 1 får også en enkel lesekontroll som viser hvilke kontoer posteringer som er koblet til tilskudd, faktisk ligger på. Da ser kassereren om føringen er konsekvent, og kan senere velge en fast tilskuddskonto i innstillingene.

Verifisering mot ekte Fiken-data (bare GET) skjer på Windows-maskinen etter steg 2: velg et kjent tilskudd og sjekk at «brukt» og «mottatt» stemmer med prosjektrapporten i Fiken.

### Avklart 26.11.2026
1. **Tilskuddskonto:** usikkert om tilskudd er ført konsekvent på én konto. Appen bruker derfor ikke en fast konto, men søker bredt og rangerer forslagene (se over).
2. **Flere tilskudd på samme prosjekt:** ja. Andel i prosent per prosjekt og tilskudd, sum maks 100 %.
3. **Hva teller som «brukt»:** brutto kostnader til å begynne med.
4. **Tilskudd uten prosjekt:** finnes. Egen type *Driftstilskudd* med kontoer og/eller manuelle bruk-linjer.

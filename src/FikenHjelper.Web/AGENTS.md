# FikenHjelper.Web

| Setting | Value |
|---------|-------|
| **Interactivity Mode** | Server |
| **Interactivity Scope** | Global |

## Rendering configuration
Appen bruker global Interactive Server med prerendering. `App.razor` setter `@rendermode="PageRenderMode"` på `<Routes />` og
`<HeadOutlet />`, der `PageRenderMode` er `HttpContext.AcceptsInteractiveRouting() ? InteractiveServer : null`.
Det gjør at ruteren kjører interaktivt, og da fanger `NavigationLock` også lenker i appen, menyen og Tilbake-knappen
(med statisk ruter går disse via forbedret navigasjon og når aldri `OnBeforeInternalNavigation`).

- Alle sider er interaktive og skal ikke ha egen `@rendermode`.
- Sider som må være statisk SSR (bruker `HttpContext`, skjemaer med `[SupplyParameterFromForm]` e.l.) merkes `@attribute [ExcludeFromInteractiveRouting]`. Nå gjelder det bare `Error.razor`.
- Minimal-API-endepunktene (`/fiken/oauth/*`, `/budsjett/eksport`, `/tilskudd/eksport`) ligger utenfor Razor-rutene. Lenker til filnedlasting har `download`-attributt, og OAuth-innloggingen startes med `NavigateTo(..., forceLoad: true)`.

## Adding new components
- Create new `.razor` files in `Components/Pages/` for routable pages or `Components/` for shared components.
- Nye sider blir interaktive automatisk. Bruk `[ExcludeFromInteractiveRouting]` bare når siden må være statisk.
- MudBlazor-providerne ligger én gang i `MainLayout`, bare for interaktive ruter (`Components/Shared/MudRootProviders.razor` og `MudOverlayProviders.razor`). Sider skal ikke ha egne providere, fordi duplikater kaster unntak.
- Feilgrensen ligger i `MainLayout`. Sider skal ikke pakkes inn i en egen.

## Datatilgang
- Komponenter kan injisere tjenester direkte (filsystem, serveravhengige API-er). Det trengs ikke noe HTTP-API-lag.

## Miljø og begrensninger
- Interaktive komponenter kjører på serveren via SignalR. `HttpContext` er tilgjengelig i statiske komponenter og under prerendering, men ikke i interaktive komponenter mens kretsen lever.
- Bare `App.razor` og sider med `[ExcludeFromInteractiveRouting]` kan stole på `HttpContext` via `[CascadingParameter]`.
- Nettleser-API-er er ikke direkte tilgjengelige. Bruk `IJSRuntime` i interaktive komponenter.
- `ISnackbar` er delt av hele kretsen og overlever sidebytter. Meldinger med handling (f.eks. «Angre») må fjernes i `Dispose()`.

## Ikke gjør dette
- Ikke sett `@rendermode` på enkeltsider. Rendermodus settes globalt i `App.razor`.
- Ikke injiser `HttpContext` i interaktive komponenter. Den er ikke tilgjengelig mens kretsen lever.
- Ikke fjern `@rendermode` fra `<Routes>` og `<HeadOutlet>` i `App.razor`, ellers slutter `NavigationLock` å virke for interne lenker.
- Ikke slå på automatisk pause av kretsen (AutoPause / `RequestCircuitPauseAsync`), fordi ulagret skjematilstand går tapt.

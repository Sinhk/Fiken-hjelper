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
- Hver side som bruker MudBlazor har `<MudProviders />` øverst (layouten har ingen).

## Data access
- Components can inject services directly — EF Core DbContext, file system, server-only APIs. No HTTP API layer needed.

## Environment constraints
- Interactive components run on the server via SignalR. `HttpContext` is available in static components (og under prerendering) but NOT in interactive components during the SignalR circuit lifetime.
- Bare `App.razor` og sider med `[ExcludeFromInteractiveRouting]` kan stole på `HttpContext` via `[CascadingParameter]`.
- Browser APIs are not directly available — use `IJSRuntime` interop in interactive components.

## Don'ts
- Don't add `@rendermode` på enkeltsider: rendermodus settes globalt i `App.razor`.
- Don't inject `HttpContext` in interactive components — it's not available during SignalR circuit lifetime.
- Don't fjern `@rendermode` fra `<Routes>`/`<HeadOutlet>` i `App.razor`, ellers slutter `NavigationLock` å virke for interne lenker.

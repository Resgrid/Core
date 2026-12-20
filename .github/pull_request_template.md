## Summary

<!-- What changes and why. Link the issue: "Fixes #123". Commit messages: RG-Txxx Summary. -->

## Areas affected

<!-- Tick every part whose behaviour, build or deployment changes. -->

- [ ] Web app (`Resgrid.Web`)
- [ ] API (`Resgrid.Web.Services`)
- [ ] Workers (`Resgrid.Workers.*`, `Resgrid.TrackerGateway`)
- [ ] Other hosts (Eventing, Broker, MCP, TTS)
- [ ] Shared services, model or data access
- [ ] Providers (email, messaging, voice, payments and other integrations)
- [ ] None (tooling, CI or docs only)

## Database

- [ ] No schema or data change
- [ ] SQL Server migration added (`Resgrid.Providers.Migrations`)
- [ ] PostgreSQL migration added (`Resgrid.Providers.MigrationsPg`)
- [ ] Safe on a live database: no long table locks, and the running version keeps working until the deploy finishes

## How it was tested

<!-- Unit, integration or browser tests; manual checks against a local or QA department. Say what was not tested. -->

## Checklist

- [ ] Tests added or updated; `dotnet build` and `dotnet test` pass.
- [ ] Every query, endpoint and cache key is scoped to the caller's department (`DepartmentId`), and access is checked before data is read or changed.
- [ ] New or changed text goes through `Resgrid.Localization` in all ten languages.
- [ ] New services, repositories and providers are registered in their Autofac module and injected through the constructor (see [AGENTS.md](https://github.com/Resgrid/Core/blob/master/AGENTS.md)).
- [ ] New settings are `public static` fields in `Resgrid.Config` with a safe default for self-hosted installs.
- [ ] v4 API changes keep working for apps already installed and carry Swagger XML docs.
- [ ] Cached data that changes is invalidated or bypassed where fresh data is needed.
- [ ] No passwords, tokens, personal, call or department details in code, logs, screenshots or this description.

# src: C# Architecture Contract

One area (`WorkItem`) shows every layer; read it before writing a new one, and make new ones with `dotnet new bereich`.

- **`Tabularasa.Kit`** (net8.0;net10.0): helpers without packages. Expected failures are `Result<T>` with an `AppError`, never an exception.
- **`Tabularasa.Domain`**: rules, types and repository interfaces. No database, web or UI package.
- **`Tabularasa.Application`**: use cases. Knows neither HTTP nor SQL.
- **`Tabularasa.Data`**: parameterized raw SQL with Dapper over `IDbConnectionFactory`. No Entity Framework. Migrations are new files in `sql/migrations/`;
  an applied one is never edited. Several writes that belong together go through `DbTransactionScope`.
- **`Tabularasa.Api`**: controllers, no minimal API. HTTP in, HTTP out; mapping is written by hand in `Mapping/`.
- **`Tabularasa.Client`**: `Generated/` comes from Kiota. After a change of the API run `scripts/update-client.ps1` and commit both.
- **`Tabularasa.Web`**: Blazor. Uses the client only; logic sits in the page model, not in the `.razor` file.
- **Style**: switch expressions instead of nested `?:`, early return instead of `else`, `sealed` by default, comments say why.
- **Tests** (`MSTest.Sdk`, Microsoft.Testing.Platform): every change brings a test that is red without it.

# Additional Instructions
- git workflow @../docs/git-instructions.md

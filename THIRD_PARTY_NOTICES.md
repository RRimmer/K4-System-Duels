# Third-party libraries supplied with K4-System-Duels SQL

The build uses the [K4-System](https://github.com/karola3vax/K4-System) shared interface by karola3vax in `K4-SharedApi/` ([GPL v3](LICENSE-K4-SharedApi.md)). The server loads the original shared API installed with K4-System.

| File(s) in the package | Package and version | Licence | Project |
| --- | --- | --- | --- |
| `Microsoft.Data.Sqlite.dll` | Microsoft.Data.Sqlite.Core 10.0.12 | MIT | https://github.com/dotnet/efcore |
| `Microsoft.Extensions.DependencyInjection.Abstractions.dll` | Microsoft.Extensions.DependencyInjection.Abstractions 10.0.13 | MIT | https://github.com/dotnet/runtime |
| `Microsoft.Extensions.Logging.Abstractions.dll` | Microsoft.Extensions.Logging.Abstractions 10.0.13 | MIT | https://github.com/dotnet/runtime |
| `MySqlConnector.dll` | MySqlConnector 2.6.2 | MIT | https://github.com/mysql-net/MySqlConnector |
| `SQLitePCLRaw.core.dll` | SQLitePCLRaw.core 2.1.12 | Apache-2.0 | https://github.com/ericsink/SQLitePCL.raw |
| `SQLitePCLRaw.provider.e_sqlite3.dll` | SQLitePCLRaw.provider.e_sqlite3 2.1.12 | Apache-2.0 | https://github.com/ericsink/SQLitePCL.raw |
| `runtimes/linux-x64/native/libe_sqlite3.so`, `runtimes/win-x64/native/e_sqlite3.dll` | SQLitePCLRaw.lib.e_sqlite3 2.1.12 (a build of SQLite) | Apache-2.0 (package); SQLite itself is in the public domain | https://github.com/ericsink/SQLitePCL.raw, https://sqlite.org/copyright.html |

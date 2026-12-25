# KasuMeta

## No comments in code

Never write comments, in any language. Enforce a constraint with a lint rule whose message gives
the reason. Put a rare explanation in `docs/context/<topic>.md`, and don't read those files unless
you need the context of that feature or change.

The build enforces this for C# only. The rules are in `analyzers/KasuMeta.Analyzers`, with tests in
`tests/Jellyfin.Plugin.KasuMeta.Tests/Analyzers`:

| Rule | Reports |
| --- | --- |
| `KM0001` | Any comment, unless the file is in `analyzers/comment-baseline.txt` |
| `KM0002` | An API type named like one of Jellyfin's |

The baseline lists files that had comments before the rule. Never add a file to it. When you remove
a file's last comment, remove its line.

`KasuMeta.Analyzers` is deliberately not in `KasuMeta.sln`: the projects build it by reference.

## Tests

`dotnet test` needs the .NET 10 SDK. Without it, use Docker from Git Bash:

```sh
MSYS_NO_PATHCONV=1 docker run --rm -v "$(pwd -W):/src" -w /src mcr.microsoft.com/dotnet/sdk:10.0 \
  dotnet test -p:JellyfinVersion=12.0.0
```

CI tests 12.0.0, 12.1.0 and the newest 12.x.

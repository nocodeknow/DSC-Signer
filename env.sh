# source this: keeps the SDK, packages and caches inside the project folder
R="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
export DOTNET_ROOT="$R/.tools/dotnet" DOTNET_CLI_HOME="$R/.tools/home" NUGET_PACKAGES="$R/.tools/nuget"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 AVALONIA_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
export PATH="$DOTNET_ROOT:$PATH"

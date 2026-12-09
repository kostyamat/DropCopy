# Build environment for this machine: the .NET SDK lives in C:\dotnet.
# The user variables still point at D:\dotnet (the old toolchain on the failing disk), so they are overridden here for this process only.
$env:DOTNET_ROOT = 'C:\dotnet'
$env:DOTNET_CLI_HOME = 'C:\dotnet\cli-home'
$env:NUGET_PACKAGES = 'C:\dotnet\nuget-packages'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$env:PATH = 'C:\dotnet;' + $env:PATH

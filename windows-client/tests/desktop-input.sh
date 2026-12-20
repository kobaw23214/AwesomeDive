#!/bin/sh
# Exercise production mapping and INPUT construction without Windows, a
# running client or any call to an operating system injection API.
set -eu
cd "$(dirname "$0")/.."
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
cp FullDesktopInput.cs FullDesktopLayout.cs DesktopTyping.cs DesktopMonitor.cs Protocol/Contracts.cs "$tmp/"
cp tests/desktop-input.csx "$tmp/Test.cs"
cat >"$tmp/Test.csproj" <<'XML'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
    <NuGetAudit>false</NuGetAudit>
  </PropertyGroup>
</Project>
XML
dotnet run --project "$tmp/Test.csproj" -c Release

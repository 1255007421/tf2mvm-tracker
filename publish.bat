@echo off
setlocal
set "project=%~dp0src\Tf2MvmTracker\Tf2MvmTracker.csproj"
set "output=%~dp0publish"
if not "%~1"=="" set "output=%~f1"
set "publish_options=-c Release -r win-x64 -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -p:DebugSymbols=false"

dotnet publish "%project%" %publish_options% --self-contained false -o "%output%\win-x64-lite"
if errorlevel 1 exit /b %errorlevel%

dotnet publish "%project%" %publish_options% --self-contained true -p:EnableCompressionInSingleFile=true -o "%output%\win-x64"
exit /b %errorlevel%

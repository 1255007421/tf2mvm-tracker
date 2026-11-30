@echo off
setlocal
set "arch=%~1"
if "%arch%"=="" set "arch=arm64"
if /i "%arch%"=="aarch64" set "arch=arm64"
if /i "%arch%"=="amd64" set "arch=x64"
if /i "%arch%"=="x86_64" set "arch=x64"

if /i not "%arch%"=="arm64" if /i not "%arch%"=="x64" (
    echo Usage: publish-linux.bat [arm64^|x64]
    exit /b 1
)

set "project=%~dp0src\Tf2MvmCloudAdmin\Tf2MvmCloudAdmin.csproj"
set "output=%~dp0publish-linux-%arch%"
if exist "%output%" rmdir /s /q "%output%"

echo Publishing self-contained linux-%arch% build to "%output%"...
dotnet publish "%project%" -c Release -r "linux-%arch%" --self-contained true -p:DebugType=None -p:DebugSymbols=false -o "%output%"
exit /b %ERRORLEVEL%

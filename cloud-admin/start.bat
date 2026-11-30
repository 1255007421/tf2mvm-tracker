@echo off
setlocal
cd /d "%~dp0" || exit /b 1
dotnet run --project "src\Tf2MvmCloudAdmin\Tf2MvmCloudAdmin.csproj" --no-launch-profile -- --urls http://127.0.0.1:5280 --contentRoot "%~dp0src\Tf2MvmCloudAdmin" --DatabasePath "%~dp0data\tf2mvm.sqlite"
set "TF2MVM_EXIT=%ERRORLEVEL%"
if not "%TF2MVM_EXIT%"=="0" pause
exit /b %TF2MVM_EXIT%

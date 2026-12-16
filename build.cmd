@echo off
chcp 65001 >nul
setlocal
echo === Dell G15 Console 构建 ===
where dotnet >nul 2>nul
if errorlevel 1 (
  echo [x] 未找到 dotnet，请先安装 .NET 8 SDK: https://dotnet.microsoft.com/download/dotnet/8.0
  pause & exit /b 1
)
dotnet publish "%~dp0src\DellG15Console\DellG15Console.csproj" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None
if errorlevel 1 ( echo [x] 构建失败 & pause & exit /b 1 )
echo.
echo [ok] 输出: %~dp0src\DellG15Console\bin\Release\net8.0-windows\win-x64\publish\DellG15Console.exe
pause

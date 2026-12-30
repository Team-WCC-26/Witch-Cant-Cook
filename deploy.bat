@echo off
setlocal

pushd "%~dp0"

set "NO_PAUSE=0"
if /I "%~1"=="--no-pause" set "NO_PAUSE=1"

set "PROTOCOL_PROJECT=.\Protocol\Protocol.csproj"
set "PROTOCOL_DLL=.\Protocol\bin\Release\netstandard2.1\Protocol.dll"
set "UNITY_PROTOCOL_DLL=.\Assets\Plugins\Protocol.dll"

set "SERVER_PROJECT=.\Server\Server.csproj"
set "SERVER_DLL=.\Server\bin\Release\netstandard2.1\Server.dll"
set "UNITY_SERVER_DIR=.\Assets\Plugins\Server"
set "UNITY_SERVER_DLL=.\Assets\Plugins\Server\Server.dll"

echo.
echo ========================================
echo Witch-Cant-Cook P2P Plugin Sync
echo ========================================
echo.

echo [1/4] Building Protocol (Release, netstandard2.1)...
dotnet build "%PROTOCOL_PROJECT%" -c Release -f netstandard2.1

if errorlevel 1 (
    echo.
    echo [FAIL] Protocol build failed.
    goto :fail
)

echo.
echo [2/4] Building Server (Release, netstandard2.1)...
dotnet build "%SERVER_PROJECT%" -c Release -f netstandard2.1

if errorlevel 1 (
    echo.
    echo [FAIL] Server build failed.
    goto :fail
)

echo.
echo [3/4] Syncing DLLs to Unity Assets\Plugins...

if not exist "%PROTOCOL_DLL%" (
    echo.
    echo [FAIL] Protocol.dll not found: %PROTOCOL_DLL%
    goto :fail
)

if not exist "%SERVER_DLL%" (
    echo.
    echo [FAIL] Server.dll not found: %SERVER_DLL%
    goto :fail
)

if not exist "%UNITY_SERVER_DIR%" (
    mkdir "%UNITY_SERVER_DIR%"
)

copy /Y "%PROTOCOL_DLL%" "%UNITY_PROTOCOL_DLL%"
if errorlevel 1 (
    echo.
    echo [FAIL] Failed to copy Protocol.dll.
    goto :fail
)

copy /Y "%SERVER_DLL%" "%UNITY_SERVER_DLL%"
if errorlevel 1 (
    echo.
    echo [FAIL] Failed to copy Server.dll.
    goto :fail
)

echo.
echo [4/4] Verifying SHA256 hashes...

for /f "tokens=*" %%H in ('certutil -hashfile "%PROTOCOL_DLL%" SHA256 ^| findstr /r /v "^SHA256 CertUtil"') do set "SRC_PROTOCOL_HASH=%%H"
for /f "tokens=*" %%H in ('certutil -hashfile "%UNITY_PROTOCOL_DLL%" SHA256 ^| findstr /r /v "^SHA256 CertUtil"') do set "DST_PROTOCOL_HASH=%%H"

for /f "tokens=*" %%H in ('certutil -hashfile "%SERVER_DLL%" SHA256 ^| findstr /r /v "^SHA256 CertUtil"') do set "SRC_SERVER_HASH=%%H"
for /f "tokens=*" %%H in ('certutil -hashfile "%UNITY_SERVER_DLL%" SHA256 ^| findstr /r /v "^SHA256 CertUtil"') do set "DST_SERVER_HASH=%%H"

if /I not "%SRC_PROTOCOL_HASH%"=="%DST_PROTOCOL_HASH%" (
    echo [FAIL] Protocol.dll hash mismatch.
    goto :fail
)

if /I not "%SRC_SERVER_HASH%"=="%DST_SERVER_HASH%" (
    echo [FAIL] Server.dll hash mismatch.
    goto :fail
)

echo [OK] Protocol.dll : %DST_PROTOCOL_HASH%
echo [OK] Server.dll   : %DST_SERVER_HASH%

echo.
echo ========================================
echo Plugin sync successful!
echo ========================================
echo.
echo Protocol.dll -^> %UNITY_PROTOCOL_DLL%
echo Server.dll   -^> %UNITY_SERVER_DLL%
echo.
echo ========================================
echo.

popd
if "%NO_PAUSE%"=="0" pause
exit /b 0

:fail
popd
if "%NO_PAUSE%"=="0" pause
exit /b 1

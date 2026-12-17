@echo off
setlocal
REM ============================================================
REM DllTrace 发布脚本
REM   publish.bat standalone  : 自包含单文件 (目标机无需安装任何运行时)  [推荐]
REM   publish.bat light       : 依赖框架单文件 (体积小, 目标机需安装
REM                             .NET 9 Desktop Runtime, 未装时弹官方下载提示)
REM   publish.bat both        : 两种都构建
REM 产物输出: DllTrace\publish\standalone 与 DllTrace\publish\framework-dependent
REM ============================================================

set MODE=%1
if "%MODE%"=="" set MODE=standalone
cd /d "%~dp0"

set COMMON=-c Release -r win-x64 ^
 -p:PublishSingleFile=true ^
 -p:IncludeNativeLibrariesForSelfExtract=true ^
 -p:EnableCompressionInSingleFile=true ^
 -p:PublishTrimmed=false

if /i "%MODE%"=="standalone" goto standalone
if /i "%MODE%"=="light" goto light
if /i "%MODE%"=="both" goto both
echo 未知模式: %MODE%  (可用: standalone / light / both)
exit /b 1

:standalone
echo [1/1] 构建自包含单文件 exe ...
dotnet publish DllTrace.csproj %COMMON% --self-contained true -o publish\standalone
goto done

:light
echo [1/1] 构建依赖框架单文件 exe ...
REM 注意: 框架依赖模式不支持单文件压缩 (NETSDK1176), 故去掉压缩参数
dotnet publish DllTrace.csproj -c Release -r win-x64 --self-contained false ^
 -p:PublishSingleFile=true ^
 -p:IncludeNativeLibrariesForSelfExtract=true ^
 -o publish\framework-dependent
goto done

:both
echo [1/2] 构建自包含单文件 exe ...
dotnet publish DllTrace.csproj %COMMON% --self-contained true -o publish\standalone
echo [2/2] 构建依赖框架单文件 exe ...
dotnet publish DllTrace.csproj %COMMON% --self-contained false -o publish\framework-dependent
goto done

:done
echo.
echo 发布完成, 产物目录:
dir /b publish
endlocal

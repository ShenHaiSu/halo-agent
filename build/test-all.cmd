@echo off
REM 本地全量测试并行入口：同时跑后端与前端，与 build\format.cmd 风格一致。
setlocal
cd /d "%~dp0.."
node build\test-all.mjs %*
exit /b %errorlevel%

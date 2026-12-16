@echo off
rem DEV-ONLY: start the local stack with retail entry packet replay (captures\dev_entry_replay).
call "%~dp0start-all.cmd" replay %*

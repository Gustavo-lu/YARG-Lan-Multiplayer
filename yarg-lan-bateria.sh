#!/bin/sh
# Abre o YARG LAN com o bridge da bateria; o bridge espera a bateria ligar e fecha junto com o jogo
BRIDGE_DIR="$HOME/Área de trabalho/CH/Linux - Standalone"
GAME_DIR="$HOME/Área de trabalho/YARC/Build/YARG-LAN-Linux"
cd "$BRIDGE_DIR" || exit 1
# reinicia o bridge se a bateria desligar e religar
sh -c 'while true; do until grep -qs "^Xbox 360 Wireless Receiver" /sys/class/input/input*/name; do sleep 1; done; sleep 1; python3 -I ./bateria-bridge.py; sleep 1; done' &
BRIDGE=$!
cd "$GAME_DIR" && ./YARG.x86_64 "$@"
pkill -P $BRIDGE 2>/dev/null; kill $BRIDGE 2>/dev/null

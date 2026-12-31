#!/bin/sh
# Installs PrintCourier for the current user, without root: ./install.sh        Removes it again: ./install.sh --remove
set -eu
here=$(cd "$(dirname "$0")" && pwd)
data=${XDG_DATA_HOME:-$HOME/.local/share}
program=$HOME/.local/lib/printcourier
command=$HOME/.local/bin/printcourier
units=${XDG_CONFIG_HOME:-$HOME/.config}/systemd/user

if [ "$(id -u)" = 0 ]; then
  echo "Run it as the user who prints, not as root." >&2
  exit 1
fi

if [ "${1:-}" = --remove ]; then
  rm -rf "$program"
  rm -f "$command" "$data/applications/printcourier.desktop" "$data/icons/hicolor/256x256/apps/printcourier.png" \
    "$units/printcourier.service" "${XDG_CONFIG_HOME:-$HOME/.config}/autostart/printcourier.desktop"
  echo "Removed. The pairing and the log stay in ~/.config/printcourier and ~/.local/state/printcourier."
  exit 0
fi

mkdir -p "$program" "$(dirname "$command")" "$data/applications" "$data/icons/hicolor/256x256/apps" "$units"
for file in "$here"/program/*; do
  # A running agent keeps the old file, the new one takes effect after a restart.
  cp "$file" "$program/$(basename "$file").new"
  mv -f "$program/$(basename "$file").new" "$program/$(basename "$file")"
done
ln -sf "$program/printcourier" "$command"
sed "s|^Exec=.*|Exec=\"$command\"|" "$here/printcourier.desktop" > "$data/applications/printcourier.desktop"
sed "s|^ExecStart=printcourier|ExecStart=$command|" "$here/printcourier.service" > "$units/printcourier.service"
cp "$here/printcourier.png" "$data/icons/hicolor/256x256/apps/printcourier.png"
echo "Installed. Start PrintCourier from the menu of applications, or run: $command"

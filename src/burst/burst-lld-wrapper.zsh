#!/bin/zsh
# .NET 8 passes bcl's Mono-style single quotes through literally; strip them, then run the real linker.
a=(); for x in "$@"; do x=${x#\'}; x=${x%\'}; a+=("$x"); done
exec "${0}.real" "${a[@]}"

# Keep SDK packages isolated from previous installs of the same version.
unset RestoreSources RestoreAdditionalProjectSources
export HK_VALIDATION_FEED="$feed"
export HK_VALIDATION_CACHE="${NUGET_PACKAGES:-$HOME/.nuget/packages}"
export NUGET_PACKAGES="$stage/packages"
config="$PWD/../nuget/local.config"
if command -v cygpath >/dev/null; then
    config=$(cygpath -aw "$config")
    HK_VALIDATION_FEED=$(cygpath -aw "$HK_VALIDATION_FEED")
    HK_VALIDATION_CACHE=$(cygpath -aw "$HK_VALIDATION_CACHE")
    NUGET_PACKAGES=$(cygpath -aw "$NUGET_PACKAGES")
fi
sources=("-p:RestoreConfigFile=$config")

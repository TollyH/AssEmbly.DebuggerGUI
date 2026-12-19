# Stop executing script if a command fails
set -euo pipefail

publishFolder="Publish/Linux"

echo
echo "Deleting existing publish folder."
rm -rf "$publishFolder"

echo
echo "Starting build"
dotnet publish AssEmbly.DebuggerGUI.csproj -p:PublishProfile="Properties/PublishProfiles/FolderProfileLinux.pubxml" -p:TreatWarningsAsErrors=true -warnaserror

echo
zipName="AssEmbly.DebuggerGUI.zip"
echo "Compressing into $zipName..."

zipPath="$publishFolder/$zipName"
zip -j "$zipPath" "$publishFolder"/* LICENSE -x '*.pdb'

echo "Done."

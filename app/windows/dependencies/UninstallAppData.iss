[Code]
// Shared by setup-x64.iss and setup-arm64.iss: what "remove all app data" deletes.
procedure DeleteAppDataFiles(const Pattern: String);
begin
  // Wildcards allowed. DelTree also deletes a read-only file, which DeleteFile
  // refuses. False/True/False: files only, never a folder or its contents.
  DelTree(Pattern, False, True, False);
end;

// Every file the app keeps in {localappdata}\HyperWhisper, named one by one so
// that anything else in there (a recording, a file the user put there) stays.
//
// The trailing * is needed: the app writes siblings next to a file (.bak, .tmp,
// .damaged, .unreadable, -wal, -shm), and it restores settings from
// settings.json.bak or settings.v2.json when settings.json is gone.
//
// Writing a NEW file to the app data folder? Add it here. UninstallAppDataChecks
// in the smoke suite fails when an AppPaths.Combine("...") name is missing.
procedure RemoveAppDataFiles(const AppDataPath: String);
begin
  DeleteAppDataFiles(AppDataPath + '\hyperwhisper.db*');
  DeleteAppDataFiles(AppDataPath + '\settings.json*');
  DeleteAppDataFiles(AppDataPath + '\settings.v2.json*');
  DeleteAppDataFiles(AppDataPath + '\kvstore.json*');
  DeleteAppDataFiles(AppDataPath + '\license.json*');
  DeleteAppDataFiles(AppDataPath + '\pending-history.json*');
  DeleteAppDataFiles(AppDataPath + '\device_id*');
  DeleteAppDataFiles(AppDataPath + '\usage.json*');
  DeleteAppDataFiles(AppDataPath + '\vocabulary.json*');
  DeleteAppDataFiles(AppDataPath + '\history.json*');
  DeleteAppDataFiles(AppDataPath + '\local-api.json*');
  DeleteAppDataFiles(AppDataPath + '\local-api-token.bin*');
  DeleteAppDataFiles(AppDataPath + '\local-llm-gpu-load-crashes.json*');
  DeleteAppDataFiles(AppDataPath + '\local-llm-gpu-load.sentinel*');
  DeleteAppDataFiles(AppDataPath + '\muffle-restore.json*');
  DeleteAppDataFiles(AppDataPath + '\Temp\onboarding-sample-*.wav');
  // RemoveDir only removes an empty folder, so a recording in Temp stays.
  RemoveDir(AppDataPath + '\Temp');
end;

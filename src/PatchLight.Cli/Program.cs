using PatchLight.Cli;

// Script output stays English whatever the Windows language or PATCHLIGHT_LANG.
PatchLight.Core.Text.UseEnglish();
return await CliApp.RunAsync(args);

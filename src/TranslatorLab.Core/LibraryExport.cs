namespace TranslatorLab.App;

internal static class LibraryExport
{
    internal static async Task<RenPyNativePackageExportResult> ExportAsync(GameInfo game, TranslationCache? active,
        string source, string target, string output, CancellationToken token)
    {
        if (game.Engine != GameEngineKind.RenPy || GameLibrary.Inside(game.RootDirectory, output))
            throw new InvalidOperationException("请将独立语言包导出到原游戏目录以外的位置。");
        var folder = Path.Combine(GameLibrary.Root, "Exports", Guid.NewGuid().ToString("N"));
        GameLibrary.Guard(folder);
        var layer = RenPyLaunchLanguagePlan.Inspect(game.DataDirectory, source, token, target).Layer;
        // A tolerant AUTO catalog is useful for reading; it cannot establish
        // that a dialogue script is safe to include in a standalone package.
        if (source=="auto" && layer!=null) layer=layer.TextOnlyForExport();
        try
        {
            TranslationCache snapshot;
            if (active != null) snapshot = active.ExportSnapshot(folder, source, target, layer);
            else
            {
                using var index = GameLibrary.LockIndex(game.ExecutablePath);
                var library = new GameLibrary(game, token);
                using var writer = TranslationRuntime.AcquireWriterLease(library.Data);
                var cache = TranslationCache.OpenLibrary(library, source, target, token, sourceLayer: layer?.LanguageName);
                var scanner = new GameTextCatalogScanner(null, source, layer, library.Data);
                cache.RecallCatalog(await scanner.ScanAsync(game, token).ConfigureAwait(false), source, target, token);
                snapshot = cache.ExportSnapshot(folder, source, target, layer);
            }
            return await new RenPyNativePackageService().ExportAsync(snapshot, target, output, true, token, gameExecutable: game.ExecutablePath).ConfigureAwait(false);
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }
    }
}

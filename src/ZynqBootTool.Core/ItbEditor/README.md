# Code from ItbEditor

Device tree (FDT/DTB), DTS compiler/decompiler, U-Boot FIT and legacy uImage support, copied without
changes from [alexsys87/ItbEditor](https://github.com/alexsys87/ItbEditor) `src/ItbEditor.Core`,
commit `35e8fe0`. Namespaces are kept (`ItbEditor.Core.*`), so updating is a plain copy of the same files:

    Util/BigEndian.cs Util/Hex.cs Util/Compression.cs
    Fdt/FdtBlob.cs Fdt/FdtModel.cs
    Dts/Diagnostics.cs Dts/DtsChecks.cs Dts/DtsCompileOptions.cs Dts/DtsCompiler.cs Dts/DtsDecompiler.cs
    Dts/DtsPreprocessor.cs Dts/ExpressionEvaluator.cs Dts/DtsLanguage.cs Dts/DtsSource.cs
    UImage/LegacyUImage.cs
    Fit/FitImage.cs Fit/UbootTables.cs Fit/Checksums.cs Fit/FitSignatures.cs

The DTS editor control is in `src/ZynqBootTool.App/ItbEditor/Controls/CodeEditor.cs`, copied from
`src/ItbEditor/Controls/CodeEditor.cs` of the same commit (needs the AvalonEdit package). The only part of
ItbEditor's application it uses, `ItbEditor.Services.ThemeService`, is replaced by
`src/ZynqBootTool.App/ItbEditor/ThemeService.cs`.

`Util/Compression.cs` needs the managed codecs SharpCompress and K4os.Compression.LZ4.Streams
(versions in `Directory.Packages.props`).

using System.IO;
using ZynqBootTool.App.ViewModels;
using ZynqBootTool.App.Views;
using ZynqBootTool.App.Views.Pages;

namespace ZynqBootTool.App.Services;

/// <summary>
/// "--smoke-test": exercises the real UI (every page, both themes, both languages) and exits with a code:
/// 0 = passed. Used by build.yml on the Windows runner; writes %LOCALAPPDATA%\ZynqBootTool\smoke.log.
/// Add every new page to <see cref="Pages"/>.
/// </summary>
public static class SmokeTest
{
    public const string Argument = "--smoke-test";

    private static readonly Type[] Pages = [typeof(ImagePage), typeof(BuildPage), typeof(DeviceTreePage), typeof(ComparePage), typeof(StructurePage), typeof(SettingsPage)];

    public static string LogPath => Path.Combine(SettingsService.DataFolder, "smoke.log");

    public static async Task<int> RunAsync(MainWindow window, AppearanceService appearance, ImageSession session, DeviceTreePageViewModel deviceTree, ComparePageViewModel compare,
        ImagePageViewModel imagePage, string? imageFile)
    {
        var log = new List<string>();
        void Step(string text) => log.Add($"{DateTime.Now:HH:mm:ss.fff} {text}");

        try
        {
            await Task.Delay(1000);
            foreach (var page in Pages)
            {
                window.ShowPage(page);
                await Task.Delay(400);
                Step($"page {page.Name}");
            }

            // A real image: partition table, properties panel and header dump.
            if (imageFile is not null)
            {
                var read = session.Open(imageFile);
                window.ShowPage(typeof(ImagePage));
                await Task.Delay(500);
                window.ShowPage(typeof(DeviceTreePage));
                await Task.Delay(500);
                if (deviceTree.HasTree)
                {
                    // The code editor gets the text, the live check finds a broken line, Revert restores it.
                    string source = deviceTree.DtsText;
                    deviceTree.DtsText = source + "\n/ { broken = <1 ;\n";
                    var rows = await deviceTree.CheckAsync();
                    if (rows is null || !rows.Any(r => r.IsError))
                    {
                        throw new InvalidOperationException("the DTS check did not report the broken line");
                    }

                    deviceTree.RevertCommand.Execute(null);
                    await Task.Delay(300);
                    if (deviceTree.DtsText != source || deviceTree.IsModified)
                    {
                        throw new InvalidOperationException("Revert did not restore the DTS text");
                    }

                    Step($"DTS editor: {deviceTree.Trees.Count} tree(s), check reported {rows.Count(r => r.IsError)} error(s)");
                }

                // Compare: the file with itself, then with the open image after a change of bootargs.
                window.ShowPage(typeof(ComparePage));
                compare.CompareFiles(imageFile, imageFile);
                await Task.Delay(300);
                if (compare.Rows.Count < 2 || compare.Rows.Any(r => r.Status != ZynqBootTool.Core.Compare.DiffStatus.Same))
                {
                    throw new InvalidOperationException("an image compared with itself shows differences");
                }

                if (deviceTree.HasTree)
                {
                    deviceTree.Bootargs = "console=ttyPS0,115200 smoke";
                    deviceTree.ApplyBootargsCommand.Execute(null);
                    compare.UseOpenImageCommand.Execute(null);
                    compare.SwapCommand.Execute(null);
                    var changed = compare.Rows.Where(r => r.Status == ZynqBootTool.Core.Compare.DiffStatus.Changed).ToList();
                    compare.SelectedRow = changed.FirstOrDefault(r => !r.IsHeader);
                    await Task.Delay(1000);
                    if (changed.Count == 0 || !compare.DiffText.Contains("smoke", StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException("the changed bootargs are not shown by the comparison");
                    }

                    Step($"compare: {changed.Count} changed row(s), diff of {compare.SelectedRow?.Name}");
                    session.Open(imageFile);
                }

                // Security: open a signed reference image, unwrap it, sign it again with the test keys, save, verify.
                string secure = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(imageFile)!)!, "secure");
                if (File.Exists(Path.Combine(secure, "zynqmp_auth.bin")))
                {
                    session.Open(Path.Combine(secure, "zynqmp_auth.bin"));
                    window.ShowPage(typeof(ImagePage));
                    await Task.Delay(400);
                    var sec = imagePage.Security;
                    sec.PrimaryKeyPath = Path.Combine(secure, "keys", "psk4096.pem");
                    sec.SecondaryKeyPath = Path.Combine(secure, "keys", "ssk4096.pem");
                    sec.SpkId = "0x1";
                    sec.ApplyCommand.Execute(null);
                    sec.UnprotectCommand.Execute(null);
                    string signed = Path.Combine(Path.GetTempPath(), "zynqboottool-smoke-signed.bin");
                    session.Save(signed);
                    var bytes = File.ReadAllBytes(signed);
                    var report = ZynqBootTool.Core.Secure.BootImageVerifier.Verify(bytes, ZynqBootTool.Core.Boot.BootImageReader.Read(bytes));
                    if (!report.HasSecurity || !report.AllValid || !bytes.AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(secure, "zynqmp_auth.bin"))))
                    {
                        throw new InvalidOperationException("signing again with the test keys did not give the reference image");
                    }

                    File.Delete(signed);
                    Step($"security: signed again, {report.Items.Count} checks valid, PPK hash {sec.PpkHash[..16]}…");
                    session.Open(imageFile);
                }
                window.ShowPage(typeof(StructurePage));
                await Task.Delay(400);
                Step($"opened {Path.GetFileName(imageFile)}: {read.Image.Arch}, {read.Image.Partitions.Count} partitions");
            }

            // Both architectures of the editor (ZynqMP shows more fields).
            foreach (var arch in new[] { ZynqBootTool.Core.Boot.BootArch.ZynqMP, ZynqBootTool.Core.Boot.BootArch.Zynq })
            {
                session.New(arch);
                window.ShowPage(typeof(StructurePage));
                await Task.Delay(300);
                window.ShowPage(typeof(ImagePage));
                await Task.Delay(400);
                Step($"new image {arch}");
            }

            foreach (var language in new[] { LanguageMode.English, LanguageMode.Russian })
            {
                AppearanceService.ApplyLanguage(language);
                await Task.Delay(300);
                Step($"language {language}");
            }

            foreach (var theme in new[] { AppTheme.Light, AppTheme.Dark, AppTheme.System })
            {
                appearance.ApplyTheme(theme);
                await Task.Delay(300);
                Step($"theme {theme}");
            }

            Step("done");
            return 0;
        }
        catch (Exception ex)
        {
            Step("FAILED: " + ex);
            return 1;
        }
        finally
        {
            Directory.CreateDirectory(SettingsService.DataFolder);
            await File.WriteAllLinesAsync(LogPath, log);
        }
    }
}

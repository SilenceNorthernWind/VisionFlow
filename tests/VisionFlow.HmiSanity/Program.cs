using System.IO;
using VisionFlow.UI.Hmi;

namespace VisionFlow.HmiSanity;

/// <summary>
/// HMI 布局持久化的最小回归测试：旧版本迁移、导出元数据、缺失版本号、未来版本兼容。
/// 不依赖界面线程，可在命令行直接运行。
/// </summary>
internal static class Program
{
    private static int _passed;
    private static int _failed;

    private static int Main()
    {
        var dir = Path.Combine(Path.GetTempPath(), "visionflow-hmi-sanity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            TestV1Migration(dir);
            TestMissingVersion(dir);
            TestFutureVersion(dir);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }

        Console.WriteLine("=======================");
        Console.WriteLine($"通过 {_passed}，失败 {_failed}");
        return _failed == 0 ? 0 : 1;
    }

    private static void TestV1Migration(string dir)
    {
        var path = Path.Combine(dir, "v1.hmi.json");
        File.WriteAllText(path, OldLayout(versionLine: "\"Version\": 1,"));

        var document = HmiLayoutStore.Load(path);
        Check(document is not null, "v1 布局可以加载");
        Check(document!.Version == HmiDocument.CurrentVersion, $"加载后版本升级为 v{HmiDocument.CurrentVersion}");
        Check(document.HighlightChanges, "v1 迁移后默认开启变化高亮");
        Check(document.MigrationNotes.Count == 1, "v1 迁移说明记录 1 条");
        Check(document.Pages.Count == 1 && document.Pages[0].Controls.Count == 1, "v1 控件与页面完整保留");
        Check(document.Pages[0].Controls[0].Binding is not null, "v1 缺失的绑定对象已补齐");

        var exported = Path.Combine(dir, "export.hmi.json");
        HmiLayoutStore.Save(document, exported);
        var json = File.ReadAllText(exported);
        Check(json.Contains($"\"Version\": {HmiDocument.CurrentVersion}"), "导出文件写入当前结构版本");
        Check(json.Contains("\"AppVersion\""), "导出文件写入程序版本");
        Check(json.Contains("\"SavedAt\""), "导出文件写入保存时间");

        var roundTrip = HmiLayoutStore.Load(exported);
        Check(roundTrip is not null && roundTrip.MigrationNotes.Count == 0, "重新加载当前版本不再触发迁移");
        Check(roundTrip!.HighlightChanges, "变化高亮开关随布局持久化");
    }

    private static void TestMissingVersion(string dir)
    {
        var path = Path.Combine(dir, "no-version.hmi.json");
        File.WriteAllText(path, OldLayout(versionLine: string.Empty));

        var document = HmiLayoutStore.Load(path);
        Check(document is not null, "缺少版本号的布局可以加载");
        Check(document!.Version == HmiDocument.CurrentVersion, "缺少版本号时按 v1 迁移到当前版本");
        Check(document.MigrationNotes.Count >= 1,
            "缺少版本号时仍执行迁移并记录说明");
    }

    private static void TestFutureVersion(string dir)
    {
        var path = Path.Combine(dir, "v9.hmi.json");
        File.WriteAllText(path, OldLayout(versionLine: "\"Version\": 9,"));

        var document = HmiLayoutStore.Load(path);
        Check(document is not null, "更高版本布局仍可尽力加载");
        Check(document!.MigrationNotes.Any(n => n.Contains("兼容模式", StringComparison.Ordinal)),
            "更高版本提示兼容模式");
        Check(document.Pages.Count == 1, "更高版本页面仍被读取");
    }

    private static string OldLayout(string versionLine) => $$"""
{
  {{versionLine}}
  "Name": "旧布局",
  "WorkflowId": "wf-sanity",
  "WorkflowName": "回归测试",
  "Pages": [
    {
      "Name": "主界面",
      "Width": 1280,
      "Height": 720,
      "Controls": [
        {
          "Id": "c1",
          "Kind": "Text",
          "Name": "标题",
          "X": 10,
          "Y": 10,
          "Width": 200,
          "Height": 30,
          "Text": "hello"
        }
      ]
    }
  ],
  "SelectedPageIndex": 0
}
""";

    private static void Check(bool condition, string message)
    {
        if (condition)
        {
            _passed++;
            Console.WriteLine($"[PASS] {message}");
        }
        else
        {
            _failed++;
            Console.WriteLine($"[FAIL] {message}");
        }
    }
}
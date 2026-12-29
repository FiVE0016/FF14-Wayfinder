using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Wayfinder;

internal static class DiveTests
{
    // Offline only. Bind the real MeshStatus method to a fixture, never call
    // MeshStatus itself (it reads the game). Probe inspects the delegate target.
    internal static void Run(Assembly plugin, Action<bool, string> check)
    {
        const BindingFlags fields = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        const uint sea = 613;
        var localType = plugin.GetType("MappingTheRealm.LocalNavigation", true)!;
        var local = RuntimeHelpers.GetUninitializedObject(localType);
        var managerField = localType.GetFields(fields).Single(f => f.FieldType.FullName ==
            "MappingTheRealm.Navigation.TerritoryNavigation");
        var manager = RuntimeHelpers.GetUninitializedObject(managerField.FieldType);
        managerField.SetValue(local, manager);
        var map = managerField.FieldType.GetProperty("Map", fields)!;
        map.SetValue(manager, RuntimeHelpers.GetUninitializedObject(map.PropertyType));
        var dive = managerField.FieldType.GetProperty("Dive", fields)!;
        var range = dive.PropertyType.GetNestedType("Range", BindingFlags.Public | BindingFlags.NonPublic)!;
        var shape = range.GetProperty("Shape", fields)!.PropertyType;
        var volumes = Array.CreateInstance(range, 3);
        void Layer(int i, string name, Matrix4x4 transform, ushort priority, bool divable, bool underwater)
        {
            volumes.SetValue(Activator.CreateInstance(range,
                [Enum.Parse(shape, name), transform, priority, divable, underwater]), i);
        }

        // Three overlapping CN Ruby Sea volumes from the e3f1 layout, filter 0x1F077.
        // The dome and a dry exclusion both override the sea's lower priority box.
        Layer(0, "Box", Matrix4x4.CreateScale(1050, 500, 1050) *
            Matrix4x4.CreateTranslation(0, -501.6f, 0), 100, true, false);
        Layer(1, "Sphere", Matrix4x4.CreateScale(73.5f) *
            Matrix4x4.CreateTranslation(370, -120, -256), 150, false, true);
        Layer(2, "Box", new Matrix4x4(52.61759f, 0, 42.792305f, 0, 0, 66.35568f, 0, 0,
            -50.192364f, 0, 61.716732f, 0, 589.3865f, -15.60517f, -99.78857f, 1), 160, false, false);
        dive.SetValue(manager, Activator.CreateInstance(dive.PropertyType, [volumes]));
        var status = localType.GetMethod("MeshStatus", fields, Type.EmptyTypes)!
            .CreateDelegate<Func<(uint, bool, bool, bool, bool, float)>>(local);
        WaterLayer At(Vector3 point) => WaterRouting.Probe(plugin, status, sea, sea, true, point);

        var swimming = new Vector3(371.35287f, -33.191498f, -180.06334f);
        check(At(swimming) == WaterLayer.Open, "红玉海跨水层途中识别为开阔潜水区");
        check(At(new(319.692f, -120.035f, -250.904f)) == WaterLayer.Dome,
            "穿越时空的龟 · 文镇（Level 6847923）位于海底干燥穹顶");
        check(At(new(320.66357f, -120.036316f, -248.9191f)) == WaterLayer.Dome &&
            At(new(335.25046f, -120.189926f, -279.26727f)) == WaterLayer.Dome,
            "导航落点与任务后续位置仍在穹顶");
        check(At(new(562.39575f, .940038f, 840.8955f)) == WaterLayer.Dry &&
            At(new(589.3865f, -15.60517f, -99.78857f)) == WaterLayer.Dry,
            "海岸与低海拔干地不能按负高度判断为潜水");
        check(WaterRouting.Probe(plugin, status, 764, sea, true, swimming) == WaterLayer.Unknown,
            "换区后旧网格无效");
        check(WaterRouting.Probe(plugin, status, sea, sea, false, swimming) == WaterLayer.Unknown,
            "网格未就绪不推测水层");
        check(WaterRouting.Probe(typeof(DiveTests).Assembly, status, sea, sea, true, swimming) == WaterLayer.Unknown,
            "拒绝其他程序集提供的接口");
        Func<(uint, bool, bool, bool, bool, float)> wrong = () => throw new InvalidOperationException("不应调用替代接口");
        check(WaterRouting.Probe(plugin, wrong, sea, sea, true, swimming) == WaterLayer.Unknown &&
            WaterRouting.Probe(plugin, new Func<string>(() => ""), sea, sea, true, swimming) == WaterLayer.Unknown,
            "错误委托、同签名替代接口均不能授权水下路线");
    }
}

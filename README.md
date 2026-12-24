---
AIGC:
    Label: "1"
    ContentProducer: 001191440300708461136T1XGW3
    ProduceID: c060c6033890ff58e3da3a182449ee14_f6c31f71ffc211f1b7a2525400f8a581
    ReservedCode1: S5wPourlLyTJFJVwn6NdpFO4t/0V1lNU/jgaWYjr091Riqk7jYdE0mPgwmfAoapHY2o4tL3wLBJ1vD9+gTXG87zwbXvHGgkmpRPp36bJWKYEX12ySWzcDLestwGqs4xUnLW0vzZHQfG4VZeubtH9UA8md8VAPxLS+s1Cj2T1hUyhippcZzxZW/Cqt2Q=
    ContentPropagator: 001191440300708461136T1XGW3
    PropagateID: c060c6033890ff58e3da3a182449ee14_f6c31f71ffc211f1b7a2525400f8a581
    ReservedCode2: S5wPourlLyTJFJVwn6NdpFO4t/0V1lNU/jgaWYjr091Riqk7jYdE0mPgwmfAoapHY2o4tL3wLBJ1vD9+gTXG87zwbXvHGgkmpRPp36bJWKYEX12ySWzcDLestwGqs4xUnLW0vzZHQfG4VZeubtH9UA8md8VAPxLS+s1Cj2T1hUyhippcZzxZW/Cqt2Q=
---

# MirrorBoost

《Limbus Company》镜像地牢 / 战斗数值调整插件。基于 BepInEx 6（IL2CPP）与 Harmony，配套一个跑在浏览器里的「强化配置台」，改完点保存，战斗里立刻生效，不用重启游戏。

> 仅用于单人 / 离线环境自娱自乐。别拿它进联机、别拿它当竞技成绩，出了问题自己认。

## 功能

| 分区 | 内容 |
| --- | --- |
| 强化配置 | 硬币威力、最大生命、基础威力三项核心数值；Buff 按我方 / 敌方 / BOSS 三档分别设档位 |
| 常驻与弱化 | 常驻增益维持、敌方弱化 |
| BOSS 已有 buff | BOSS 身上已有的 buff 单独识别与调整，不与我方档位串味 |
| 被动 / Buff 指派 | 把指定被动、Buff、饰品指派给指定单位 |
| 持续伤害 | 燃烧、流血、震颤、破裂、沉溺等的层数与回合规则（不消耗 / 无上限 / 卡在 N / 回合不递减） |

Buff 列表、BOSS 名录、饰品列表、图标都由插件启动时从游戏 Lang 与静态数据里现场扫出来，不硬编码，游戏更新后不会立刻全变红叉。

## 环境要求

- 《Limbus Company》本体（Steam 版或私服启动器均可）
- BepInEx **6.x IL2CPP** 版（Mono 版不适用）
- 首次运行需生成 `BepInEx/interop` 程序集

## 安装

1. 把 `MirrorBoost.dll` 放进
   `<游戏目录>\BepInEx\plugins\Lethe\mods\MirrorBoost\`
2. 把 `web\` 整个目录放在同一层，即
   `<游戏目录>\BepInEx\plugins\Lethe\mods\MirrorBoost\web\index.html`
3. 启动游戏，日志里出现 `[MirrorBoost] mod dir = ...` 即加载成功
4. 游戏内按 **F8** 打开配置台（默认浏览器访问 `http://127.0.0.1:18859/`，端口被占用会自动往后顺延）

## 使用

- 顶部「保存并应用」写入配置，「重新载入」丢弃未保存改动，右侧是预设管理（另存为 / 删除）
- 数值留空 = 不干预，填 `0` = 抹平，填正数 = 抬到该值
- 热键可在 `BepInEx\config\` 下本插件的 cfg 里改 `[Hotkey] ToggleKey`（填 Unity KeyCode 名，如 `F9` / `Insert` / `Home`）

## 目录结构

```
MirrorBoost/
├─ src/                 插件源码（C#）
├─ web/                 配置台前端（单文件 index.html）
├─ docs/                改动记录与踩坑说明
├─ deploy.bat           同步 DLL 与 web 到游戏目录
├─ MirrorBoost.csproj   net6.0 工程，引用 BepInEx / Il2CppInterop / Harmony
└─ README.md
```

## 构建

```powershell
dotnet build MirrorBoost.csproj -c Release
```

依赖的是本机 BepInEx 的 DLL 路径（见 `.csproj` 的 `HintPath`），换机器要先改成自己的游戏目录。产物在 `bin\MirrorBoost.dll`。

`deploy.bat` 会在检测到 `LimbusCompany.exe` 运行时直接拒绝复制——先关游戏再部署，别问为什么。

## 已知限制

- 仅适配当前游戏版本，游戏大版本更新后静态数据字段与补丁目标可能失配
- 图标导出（Buff / 人格 / 饰品）依赖游戏内 UI 首次渲染时抓取，冷启动瞬间部分图标会短暂显示为虚线框，属于预期行为

## 免责

非官方插件，与 Project Moon 无关。使用即表示你清楚自己在改什么。仅供学习与本地娱乐，禁止用于任何商业用途或在线对战。
*（内容由AI生成，仅供参考）*

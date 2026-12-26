using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OshimaBot.Commands;
using OshimaBot.Data;
using OshimaBot.Game.Services;
using OshimaBot.Gameplay;
using OshimaBot.Models;
using OshimaBot.Security;
using OshimaBot.Services;
using Xunit;

namespace OshimaBot.Tests;

/// <summary>P1 指令层：显式注册表 + CommandRouter + 真实玩法仓储的端到端验证。</summary>
public sealed class GameplayCommandTests
{
    private const long UserId = 42;

    [Fact]
    public void Registry_RegistersP1VerbsWithoutBreakingP0Aliases()
    {
        using GameplayCommandDatabase db = new();
        CommandRegistry registry = CommandCatalog.Build(db.Dependencies);

        Assert.Equal(173, registry.All.Count);
        Assert.Equal("status", registry.Resolve("/状态")!.Command.Key);
        Assert.Equal("status", registry.Resolve("存档")!.Command.Key);
        Assert.Equal("gacha-ten", registry.Resolve("/十连抽卡")!.Command.Key);
        Assert.Equal("char", registry.Resolve("查角色 1")!.Command.Key); // 旧别名未被「我的角色」抢走
        Assert.Equal("characters", registry.Resolve("/我的角色")!.Command.Key);

        CommandMatch party = registry.Resolve("/小队 加入 @2")!;
        Assert.Equal("party", party.Command.Key);
        Assert.Equal(new[] { "加入", "@2" }, party.Args);
        Assert.Equal("x10", Assert.Single(registry.Resolve("/抽卡 x10")!.Args));
        Assert.Equal("@3", Assert.Single(registry.Resolve("/领奖 @3")!.Args));
        Assert.Equal(2, registry.Resolve("/背包 p2")!.Page);
    }

    [Fact]
    public async Task Router_SignInQuestsAndClaimChainWorks()
    {
        using GameplayCommandDatabase db = new();
        CommandRouter router = db.CreateRouter();

        string signin = await RouteAsync(router, "/签到");
        string quests = await RouteAsync(router, "/每日任务");
        string claim = await RouteAsync(router, "/领奖 @1");
        string repeat = await RouteAsync(router, "/领奖 @1");
        string status = await RouteAsync(router, "/状态");

        Assert.Contains("签到成功", signin);
        Assert.Contains("可领取", quests);
        string questText = MarkdownText.Decode(quests);
        Assert.DoesNotContain("FunGame模拟", questText);       // 模拟按钮已从每日任务移除
        Assert.Contains("一键领取", questText);
        Assert.Contains("任务奖励已领取", claim);
        Assert.Contains("已领取", repeat);
        Assert.Contains("指令未能完成", repeat);
        Assert.Contains("旅人档案", status);
        Assert.Contains("金币", status);
    }

    [Fact]
    public async Task Router_UnknownCharacterShowsTwoHintsWithPlaceholders()
    {
        using GameplayCommandDatabase db = new();
        CommandRouter router = db.CreateRouter();

        BotReply reply = (await RouteReplyAsync(router, "/查角色 99999"))!;
        string markdown = reply.Markdown!.Content!;
        string decoded = MarkdownText.Decode(markdown);

        // 两种语义都给：内容包模板 / 玩家自己的角色。
        Assert.Contains("内容包模板", decoded);
        Assert.Contains("你自己的角色", decoded);
        // show 展示参数占位，点击只填命令本体 —— 不把示例编号真的填进去。
        List<string> inserts = MarkdownText.Inserts(markdown);
        Assert.Contains("/查角色 ", inserts);
        Assert.Contains("/我的角色 ", inserts);
        Assert.DoesNotContain("/查角色 1", inserts);
    }

    [Fact]
    public async Task Router_ClaimWithoutIndexClaimsAll()
    {
        using GameplayCommandDatabase db = new();
        CommandRouter router = db.CreateRouter();
        await RouteAsync(router, "/签到");

        string claim = await RouteAsync(router, "/领奖");
        Assert.Contains("已一键领取", claim);
        Assert.Contains("1 项任务", claim);
        string repeat = await RouteAsync(router, "/领奖");
        Assert.Contains("没有可领取", repeat);
    }

    [Fact]
    public async Task Router_BagReferencesLockAndSalvageWork()
    {
        using GameplayCommandDatabase db = new();
        CommandRouter router = db.CreateRouter();
        await TestItems.SeedAsync(db.Provider, UserId, 3);   // 旧版注册不带物品

        Assert.Contains("抽卡", await RouteAsync(router, "/抽卡 3"));
        string bag = await RouteAsync(router, "/背包");
        Assert.Contains("@1", bag);
        // 物品行品质后带类型名（如「普通 · 武器 · 高穴」），提示行都是可点链接。
        Assert.Matches(@"@1 普通 · [^·]+ · ", bag);
        // 照抄旧版 GetInventoryInfo2：每件物品第二行是 core 的描述/标签段。
        Assert.Contains("  └ ", bag);
        List<string> bagInserts = MarkdownText.Inserts(bag);
        Assert.Contains("/品质分解", bagInserts);
        Assert.Contains("/库存搜索", bagInserts);
        Assert.Contains("/兑换金币", bagInserts);
        Assert.Contains("/合成魔法卡", bagInserts);
        Assert.DoesNotContain(bagInserts, x => x.Contains('@') || x.Contains('<'));
        Assert.Contains("物品已锁定", await RouteAsync(router, "/锁定 @1"));
        Assert.Contains("锁定或绑定", await RouteAsync(router, "/分解 @1"));
        Assert.Contains("物品已解锁", await RouteAsync(router, "/解锁 @1"));
        Assert.Contains("分解完成", await RouteAsync(router, "/分解 @1"));
    }

    /// <summary>
    /// 礼包使用（旧版 UseItemCustom）：Core 的 OnItemUsed 对礼包是空实现，
    /// 玩法层按 CatalogId 回内容包读 Gifts 发奖。验证金币/材料入账、礼包被消耗。
    /// </summary>
    [Fact]
    public async Task Router_GiftBoxOpeningGrantsRewards()
    {
        using GameplayCommandDatabase db = new();
        CommandRouter router = db.CreateRouter();
        await RouteAsync(router, "/我的角色");     // 建档

        // 发一个「圣诞礼包」：金币 10000 + 材料 100 + 圣诞限定袜子 1。
        string granted = await RouteAsAdminAsync(router, "/发放物品 圣诞礼包 x1");
        Assert.Contains("物品已发放", granted);

        IPlayerService players = db.Provider.GetRequiredService<IPlayerService>();
        double creditsBefore = (await players.GetSnapshotAsync(UserId))!.Credits;

        string bagBefore = await RouteAsync(router, "/背包");
        Assert.Contains("圣诞礼包", bagBefore);

        string used = await RouteAsync(router, "/使用 @1");
        Assert.Contains("打开礼包", used);
        Assert.Contains("金币", used);

        double creditsAfter = (await players.GetSnapshotAsync(UserId))!.Credits;
        Assert.True(creditsAfter > creditsBefore,
            $"礼包金币应入账：{creditsBefore} → {creditsAfter}");
        string bagAfter = await RouteAsync(router, "/背包");
        Assert.DoesNotContain("圣诞礼包", bagAfter);  // 礼包已消耗
    }

    /// <summary>
    /// 背包物品详情：列表挂「详情」链接，点开是 core.ToStringInventory(true) 全文，
    /// 不再是只有一行名字。编号与 /背包 的 @编号 一致。
    /// </summary>
    [Fact]
    public async Task Router_BagItemDetailUsesCoreFullText()
    {
        using GameplayCommandDatabase db = new();
        CommandRouter router = db.CreateRouter();
        await TestItems.SeedAsync(db.Provider, UserId, 3);

        string bag = await RouteAsync(router, "/背包");
        Assert.Contains("/查库存物品 1", MarkdownText.Inserts(bag).Select(x => x.Trim()));

        BotReply detail = await RouteReplyAsync(router, "/查库存物品 @1");
        string text = MarkdownText.Decode(detail.Markdown!.Content!);
        Assert.Contains("库存 @1", text);
        Assert.Contains("数量：", text);
        Assert.Contains("品质：", text);
        Assert.True(text.Length > 60, $"物品详情应是 core 全文，实际 {text.Length} 字符");
    }

    /// <summary>
    /// 存档三件套的指令层：备份 → 预览（必须先看到「确认」）→ 确认执行。
    /// 预览这一步很重要，旧版是「还原存档」后再「确认还原存档」两步，新版把确认做成参数而不是另开一条指令。
    /// </summary>
    [Fact]
    public async Task Router_SnapshotBackupPreviewAndRestore()
    {
        using GameplayCommandDatabase db = new();
        CommandRouter router = db.CreateRouter();
        await RouteAsync(router, "/注册");
        await TestItems.SeedAsync(db.Provider, UserId, 2);

        Assert.Contains("已备份", await RouteAsync(router, "/备份存档 打 Boss 前"));
        Assert.Contains("存档快照", await RouteAsync(router, "/存档列表"));

        string preview = await RouteAsync(router, "/还原存档");
        Assert.Contains("确认后执行", preview);
        Assert.Contains("打 Boss 前", preview);

        Assert.Contains("已还原", await RouteAsync(router, "/还原存档 确认"));
        // 每天只给一次：第二次被拦下
        Assert.Contains("今天已经还原过", await RouteAsync(router, "/还原存档 确认"));
    }

    [Fact]
    public async Task Router_ItemExpansionCommandsAreReachable()
    {
        using GameplayCommandDatabase db = new();
        CommandRouter router = db.CreateRouter();
        await TestItems.SeedAsync(db.Provider, UserId, 2);
        string name = FunGameService.AllItems[0].Name;

        string hit = await RouteAsync(router, $"/库存搜索 {name}");
        Assert.Contains(name, hit);
        Assert.Contains("没有名称或描述包含", await RouteAsync(router, "/库存搜索 不存在的关键词"));
        Assert.Contains("钻石不足", await RouteAsync(router, "/兑换金币 10"));
        Assert.Contains("魔法卡", await RouteAsync(router, "/合成魔法卡 @1 @2 @3"));
        Assert.Contains("品质序号", await RouteAsync(router, "/品质分解 9"));
    }

    [Fact]
    public async Task Router_NoIdentityReturnsStructuredError()
    {
        using GameplayCommandDatabase db = new();
        CommandRouter router = db.CreateRouter();

        BotReply? reply = await router.RouteAsync(Message("/签到", userId: 0), new OtherData());

        Assert.NotNull(reply);
        string content = reply!.Markdown!.Content!;
        Assert.Contains("身份尚未就绪", content);
        Assert.Contains("没有发生", content);
        Assert.Contains("下一步", content);
    }

    [Fact]
    public async Task Help_ShopCategoryContainsP2Commands()
    {
        using GameplayCommandDatabase db = new();
        CommandRouter router = db.CreateRouter();

        // 照抄旧版分类后，P2 指令分散在「商店帮助」（市场/交易）与「战斗帮助」（排行榜）两类。
        string allShop = "";
        for (int page = 1; page <= 2; page++)   // 商店类 30 条 → 2 页
            allShop += MarkdownText.Decode(await RouteAsync(router, $"/商店帮助 p{page}"));
        Assert.Contains("/市场", allShop);
        Assert.Contains("/报价", allShop);
        string allBattle = "";
        for (int page = 1; page <= 3; page++)
            allBattle += MarkdownText.Decode(await RouteAsync(router, $"/战斗帮助 p{page}"));
        Assert.Contains("/排行榜", allBattle);
    }

    [Fact]
    public void FromResult_RendersSuccessAndFailureDifferently()
    {
        string ok = CommandReplies.FromResult(ActionResult.Success("标题", "状态", ["- 行"], ["/帮助"]))
            .Markdown!.Content!;
        string fail = CommandReplies.FromResult(ActionResult.Fail("发生了什么", "没有发生什么", "下一步", "/帮助"))
            .Markdown!.Content!;

        Assert.Contains("## 标题", ok);
        Assert.Contains("状态", ok);
        Assert.Contains("指令未能完成", fail);
        Assert.Contains("没有发生", fail);
        Assert.Contains("下一步", fail);
    }

    [Fact]
    public async Task Router_RoomCommandsRequireGroupAndWorkEndToEnd()
    {
        using GameplayCommandDatabase db = new();
        CommandRouter router = db.CreateRouter();

        // 私聊：多人房间明确拒绝
        Assert.Contains("群里", await RouteAsync(router, "/创建房间 混战"));

        // 群聊：建 → 列表 → 信息 → 人数不足 → 退出
        string created = await RouteGroupAsync(router, "/创建房间 混战");
        Assert.Contains("房间创建成功", created);
        string code = Regex.Match(created, @"\[ ([A-Z0-9]{7}) \]").Groups[1].Value;
        Assert.Equal(RoomRules.CodeLength, code.Length);

        Assert.Contains(code, await RouteGroupAsync(router, "/房间列表"));
        Assert.Contains("等待开局", await RouteGroupAsync(router, "/房间信息"));
        Assert.Contains("人数不足", await RouteGroupAsync(router, "/开始游戏"));
        Assert.Contains("已离开房间", await RouteGroupAsync(router, "/退出房间"));
        Assert.Contains("暂无房间", await RouteGroupAsync(router, "/房间列表"));
    }

    [Fact]
    public async Task Router_CharacterRenameGoesToReviewQueue()
    {
        using GameplayCommandDatabase db = new();
        CommandRouter router = db.CreateRouter();
        await RouteAsync(router, "/我的角色");

        Assert.Contains("没有在审核中的申请", await RouteAsync(router, "/我的改名"));
        Assert.Contains("改名申请已提交", await RouteAsync(router, "/角色改名 夜航船"));

        string mine = await RouteAsync(router, "/我的改名");
        Assert.Contains("夜航船", mine);
        Assert.Contains("角色名", mine);

        // 重复提交被拒；审核台只对管理员开放
        Assert.Contains("审核中", await RouteAsync(router, "/角色改名 另一个名字"));
        Assert.Contains("权限不足", await RouteAsync(router, "/改名审核"));
    }

    [Fact]
    public async Task Router_OfferCommandsAreReachable()
    {
        using GameplayCommandDatabase db = new();
        CommandRouter router = db.CreateRouter();
        await RouteAsync(router, "/我的角色");

        Assert.Contains("没有指定报价对象", await RouteAsync(router, "/创建报价"));
        Assert.Contains("找不到对方", await RouteAsync(router, "/创建报价 999999"));
        Assert.Contains("缺少报价编号", await RouteAsync(router, "/报价添加物品"));
        Assert.Contains("缺少物品编号", await RouteAsync(router, "/报价添加物品 1"));
        Assert.Contains("缺少物品编号", await RouteAsync(router, "/报价移除对方物品 1"));
        Assert.Contains("找不到报价", await RouteAsync(router, "/查报价 12345"));
        Assert.Contains("找不到这份报价", await RouteAsync(router, "/发送报价 12345"));
        Assert.Contains("找不到这份报价", await RouteAsync(router, "/拒绝报价 12345"));
    }

    [Fact]
    public async Task Router_StoreDetailAndWindowAreReachable()
    {
        using GameplayCommandDatabase db = new();
        CommandRouter router = db.CreateRouter();
        await RouteAsync(router, "/我的角色");

        // 缺编号给用法
        Assert.Contains("缺少商品编号", await RouteAsync(router, "/商店详情"));

        // 打开商店：列表里提示 2 分钟窗口与详情入口
        string shop = await RouteAsync(router, "/商店");
        Assert.Contains("2 分钟内有效", shop);
        Assert.Contains("商店详情", shop);

        string detail = await RouteAsync(router, "/商店详情 1");
        Assert.Contains("下单窗口", detail);
        Assert.Contains("价格", detail);

        Assert.Contains("不存在", await RouteAsync(router, "/商店详情 99"));
    }

    [Fact]
    public async Task Router_RerollCommandsAreReachable()
    {
        using GameplayCommandDatabase db = new();
        CommandRouter router = db.CreateRouter();

        await RouteAsync(router, "/我的角色");                       // 建档：自建角色

        // 新号没有钻石，先被余额拦住
        Assert.Contains("钻石不足", await RouteAsync(router, "/角色重随"));
        Assert.Contains("没有待确认的重随", await RouteAsync(router, "/确认重随"));
        Assert.Contains("没有待确认的重随", await RouteAsync(router, "/取消重随"));
    }

    [Fact]
    public async Task Router_QuestBoardCommandsAreReachable()
    {
        using GameplayCommandDatabase db = new();
        CommandRouter router = db.CreateRouter();

        string board = await RouteAsync(router, "/任务列表");
        Assert.Contains("巡逻铎京", board);
        Assert.Contains("清理下水道", board);
        Assert.Contains("物资征调", board);

        Assert.Contains("没有进行中的任务", await RouteAsync(router, "/任务信息"));
        Assert.Contains("没有进行中的任务", await RouteAsync(router, "/任务结算"));
        Assert.Contains("缺少任务编号", await RouteAsync(router, "/做任务"));

        // 接一个持续任务 → 任务信息里能看到剩余时间
        Assert.Contains("已接取任务", await RouteAsync(router, "/做任务 1"));
        string info = await RouteAsync(router, "/任务信息");
        Assert.Contains("巡逻铎京", info);
        Assert.Contains("还需", info);

        // 没到时间结算会被拒
        Assert.Contains("还没完成", await RouteAsync(router, "/任务结算"));
    }

    /// <summary>动词与参数紧贴也能走到处理器（<c>/领奖1</c> = <c>/领奖 1</c>）。</summary>
    [Fact]
    public async Task Router_AcceptsVerbAttachedToArguments()
    {
        // 不动用真时钟：领奖只看任务状态，但探索类断言在同一夹具里要稳定，统一用固定时刻。
        using GameplayCommandDatabase db = new(new FakeClock(new DateTime(2026, 11, 14, 19, 0, 0, DateTimeKind.Utc)));
        CommandRouter router = db.CreateRouter();
        await RouteAsync(router, "/我的角色");      // 先建档

        string attached = await RouteAsync(router, "/领奖1");
        string spaced = await RouteAsync(router, "/领奖 1");

        // 任务 1 没解锁是业务错误，但**必须有回应**——不能是「未识别指令」那种没反应
        Assert.Contains("尚未完成", attached);
        Assert.DoesNotContain("未识别", attached);
        Assert.Equal(spaced, attached);
    }

    /// <summary>
    /// 角色列表：**提示行照旧保留**，但里面的指令做成可点的链接（点一下填「/设主战」，编号自己补）；
    /// 底部只有 /状态 /背包 这类通用入口才做成按钮。
    /// </summary>
    [Fact]
    public async Task Router_CharacterListTurnsHintsIntoLinks()
    {
        using GameplayCommandDatabase db = new(new FakeClock(new DateTime(2026, 11, 16, 3, 0, 0, DateTimeKind.Utc)));
        CommandRouter router = db.CreateRouter();
        await RouteAsync(router, "/我的角色");                       // 建档

        BotReply list = await RouteReplyAsync(router, "/我的角色");
        string text = list.Markdown!.Content!;

        Assert.Contains("qqbot-cmd-input", text);                                  // 提示里是链接
        // 点一下只填命令本身：text 里绝不能带 @（客户端自动补空格会把「@ 1」拆成两个 token，RefIndex 解析失败）。
        Assert.Contains("/设主战", MarkdownText.Inserts(text));
        Assert.DoesNotContain("/设主战 @", MarkdownText.Inserts(text));
        Assert.Contains("/设主战 @编号", MarkdownText.Decode(text));                 // 显示的仍是完整用法

        Assert.NotNull(list.Keyboard);
        List<string> data = [.. list.Keyboard!.Content!.Rows
            .SelectMany(row => row.Buttons)
            .Select(button => button.Action?.Data ?? "")];
        Assert.Contains("/状态", data);                                            // 通用入口是按钮
        Assert.Contains("/背包", data);
        Assert.DoesNotContain(data, item => item.StartsWith("/设主战", StringComparison.Ordinal));  // 不再按角色铺按钮
    }

    /// <summary>详情页知道编号，链接直接写全：点一下就是「/设主战 1」，只剩「发送」要按。</summary>
    [Fact]
    public async Task Router_CharacterDetailLinksCarryTheIndex()
    {
        using GameplayCommandDatabase db = new(new FakeClock(new DateTime(2026, 11, 16, 3, 0, 0, DateTimeKind.Utc)));
        CommandRouter router = db.CreateRouter();
        await RouteAsync(router, "/我的角色");

        BotReply detail = await RouteReplyAsync(router, "/我的角色 @1");
        string text = detail.Markdown!.Content!;

        // 正文是 core 完整档案，不是手搓的 4 行属性 —— 信息量对齐原版。
        Assert.Contains("== 普通攻击 ==", text);
        // 带参数的动作仍是正文外的可点链接。
        Assert.Contains(Uri.EscapeDataString("/设主战 1"), text);
        Assert.Contains(Uri.EscapeDataString("/练级 1 "), text);

        Assert.NotNull(detail.Keyboard);
        List<string> data = [.. detail.Keyboard!.Content!.Rows
            .SelectMany(row => row.Buttons)
            .Select(button => button.Action?.Data ?? "")];
        Assert.Contains("/背包", data);
        Assert.Contains("/我的角色", data);                                        // 回列表
    }

    [Fact]
    public async Task Router_GrantLogAndRevokeAreReachable()
    {
        using GameplayCommandDatabase db = new();
        CommandRouter router = db.CreateRouter();
        await RouteAsync(router, "/我的角色");     // 建档，否则背包没主人

        string item = OshimaBot.Game.Services.FunGameService.AllItems
            .First(x => x.ItemType == FunGame.Core.Library.Constant.ItemType.Weapon).Name;

        // 发放：参数解析（x 数量）+ 落记录
        string granted = await RouteAsAdminAsync(router, $"/发放物品 {item} x3");
        Assert.Contains("物品已发放", granted);

        string log = await RouteAsAdminAsync(router, "/发放记录");
        Assert.Contains("发放记录", log);
        Assert.Contains(item, log);
        Assert.Contains("撤销用", log);

        // 记下记录号再撤销（指令层要把 #编号 解析成 long）
        long grantId = System.Text.RegularExpressions.Regex.Match(log, @"#(\d+)") is { Success: true } match
            ? long.Parse(match.Groups[1].Value)
            : 0;
        Assert.True(grantId > 0, "发放记录里应该带编号");

        string revoked = await RouteAsAdminAsync(router, $"/撤销发放 #{grantId} 发错人了");
        Assert.Contains("已撤销发放", revoked);
        Assert.Contains("发错人了", revoked);

        // 再撤一次要被拦
        Assert.Contains("已经撤销过", await RouteAsAdminAsync(router, $"/撤销发放 {grantId}"));

        // 非管理员打不到
        Assert.Contains("权限不足", await RouteAsync(router, $"/撤销发放 {grantId}"));
    }

    [Fact]
    public async Task Router_ExploreCommandsAreReachable()
    {
        // 本地 03:00：不在午餐（11–14）与晚餐（17–20）时段，探索许可就是基础 60，不会凭空 +30。
        using GameplayCommandDatabase db = new(new FakeClock(new DateTime(2026, 11, 14, 19, 0, 0, DateTimeKind.Utc)));
        CommandRouter router = db.CreateRouter();

        await RouteAsync(router, "/我的角色");          // 先建档，探索需要角色
        string info = await RouteAsync(router, "/探索信息");
        Assert.Contains("探索许可", info);
        Assert.Contains("60", info);
        Assert.Contains("没有进行中的探索", info);

        // 缺成员 / 缺地区编号都给用法
        Assert.Contains("没有指定探索成员", await RouteAsync(router, "/探索 1"));
        Assert.Contains("缺少地区编号", await RouteAsync(router, "/探索"));

        // 1 人 5 星 = 5 许可
        string started = await RouteAsync(router, "/探索 1 1");
        Assert.Contains("出发探索", started);
        Assert.Contains("剩余 55", started);

        // 角色被锁 & 结算没到时间
        Assert.Contains("正在探索", await RouteAsync(router, "/探索 1 1"));

        // 小队探索：没编成时给引导，缺编号给用法
        Assert.Contains("没有小队编成", await RouteAsync(router, "/小队探索 1"));
        Assert.Contains("/小队探索 1", MarkdownText.Decode(await RouteAsync(router, "/小队探索")));
        Assert.Contains("还没结束", await RouteAsync(router, "/探索结算"));
        Assert.Contains("还需", await RouteAsync(router, "/探索信息"));
    }

    [Fact]
    public async Task Router_WorldMapCommandsAreReachable()
    {
        using GameplayCommandDatabase db = new();
        CommandRouter router = db.CreateRouter();

        string map = await RouteAsync(router, "/世界地图");
        Assert.Contains("铎京城", map);
        Assert.Contains("银辉城", map);
        Assert.Contains("泰坦遗迹", map);
        Assert.Contains("13 个地区", map);

        // 编号 / 名称 / 不带参数三种写法
        string byId = await RouteAsync(router, "/查地区 1");
        Assert.Contains("星银合金", byId);
        Assert.Contains("失控的悖论引擎", byId);
        Assert.Contains("== 任务 ==", byId); // 任务栏由独立内容层 OshimaRegion.ToString 渲染
        Assert.Contains(await RouteAsync(router, "/世界地图"), await RouteAsync(router, "/查地区"));

        Assert.Contains("永燃坩埚", await RouteAsync(router, "/查地区 永燃坩埚"));
        Assert.Contains("找不到", await RouteAsync(router, "/查地区 99"));
        Assert.Contains("铎京城", await RouteAsync(router, "/主城"));
    }

    [Fact]
    public async Task Router_ActivityCommandsAreReachable()
    {
        using GameplayCommandDatabase db = new();
        CommandRouter router = db.CreateRouter();

        string list = await RouteAsync(router, "/活动");
        Assert.Contains("旅人试炼", list);
        Assert.Contains("周末疾行", list);
        Assert.Contains("双旦活动", list);

        string detail = await RouteAsync(router, "/查活动 1");
        Assert.Contains("物资征调", detail);
        Assert.Contains("以币换印", detail);

        // 新号只有 5000 金币，做不了 15000 的任务
        Assert.Contains("金币不足", await RouteAsync(router, "/做活动任务 1 2"));
        // 没做满不能领奖
        Assert.Contains("还没做满", await RouteAsync(router, "/领取奖励 1 2"));
        // 编号缺失给用法
        Assert.Contains("活动或任务编号缺失", await RouteAsync(router, "/做活动任务"));
        // 公告只有管理员能改
        Assert.Contains("权限不足", await RouteAsync(router, "/设置公告 周末双倍"));
    }

    [Fact]
    public async Task Router_ClubSubsystemIsReachable()
    {
        using GameplayCommandDatabase db = new();
        CommandRouter router = db.CreateRouter();

        // 没社团时三条子域都给明确引导，而不是崩或空回复
        Assert.Contains("没有加入任何社团", await RouteAsync(router, "/社团任务"));
        Assert.Contains("没有加入任何社团", await RouteAsync(router, "/社团商店"));
        Assert.Contains("暂无挂单", await RouteAsync(router, "/社团市场"));

        // 建团后能看到周常三个任务与货架
        Assert.Contains("社团创建成功", await RouteAsync(router, "/创建社团 ABC"));
        string tasks = await RouteAsync(router, "/社团任务");
        Assert.Contains("社团捐献", tasks);
        Assert.Contains("招募新血", tasks);
        Assert.Contains("物资征集", tasks);

        string store = await RouteAsync(router, "/社团商店");
        Assert.Contains("钻石", store);
        Assert.Contains("社团基金", store);

        // 子命令缺参数时给出用法，而不是静默失败
        Assert.Contains("领取", await RouteAsync(router, "/社团任务 领取"));
        Assert.Contains("上架", await RouteAsync(router, "/社团市场 上架"));
    }

    [Fact]
    public async Task Router_LookAndLegacyHelpReflectMigratedP1()
    {
        using GameplayCommandDatabase db = new();
        CommandRouter router = db.CreateRouter();

        string look = await RouteAsync(router, "/观察");
        string legacy = await RouteAsync(router, "/玩法帮助");

        Assert.Contains("中央广场", look);
        Assert.Contains("玩法帮助指令", legacy);     // 照抄旧版：分类帮助页
        Assert.Contains("/签到", MarkdownText.Decode(legacy));  // P1 指令在玩法类里
        string menu = await RouteAsync(router, "/帮助");
        Assert.Contains("core-v3", menu);           // 版本信息移到主菜单
    }

    /// <summary>
    /// 全指令回归（M1.5 验收项）：每一条注册指令裸调一次，必须给出可读回复，且不能落到「玩法操作出现异常」。
    /// <para>业务失败（缺参数、缺材料、次数已用）是正常回复，不算失败；模拟器指令单独测。</para>
    /// </summary>
    [Fact]
    public async Task EveryRegisteredCommand_RespondsWithoutInternalError()
    {
        using GameplayCommandDatabase db = new();
        CommandRegistry registry = CommandCatalog.Build(db.Dependencies);
        CommandRouter router = db.CreateRouter();

        Assert.Equal(173, registry.All.Count);

        List<string> failures = [];
        int checkedCommands = 0;
        foreach (ICommand command in registry.All)
        {
            // 模拟器指令是完整对局，跑起来慢，且已有专门测试。
            if (command.Key.StartsWith("sim", StringComparison.Ordinal)) continue;

            string verb = command.Aliases.Count > 0 ? command.Aliases[0] : command.Name;
            string input = verb.StartsWith('/') ? verb : "/" + verb;
            string text = await RouteAsync(router, input);
            checkedCommands++;

            if (string.IsNullOrWhiteSpace(text))
            {
                failures.Add($"{command.Key}（{input}）→ 空回复");
            }
            else if (text.Contains("玩法操作出现异常"))
            {
                string head = text.Length > 80 ? text[..80] : text;
                failures.Add($"{command.Key}（{input}）→ {head}");
            }
        }

        Assert.True(checkedCommands >= 55, $"应覆盖绝大多数指令，实际只跑了 {checkedCommands} 条");
        Assert.Empty(failures);
    }

    private static async Task<string> RouteGroupAsync(CommandRouter router, string command, long userId = UserId)
    {
        BotReply? reply = await router.RouteAsync(GroupMessage(command, userId), new OtherData());
        Assert.NotNull(reply);
        return reply!.Markdown?.Content ?? reply.Text ?? "";
    }

    private static ThirdPartyMessage GroupMessage(string detail, long userId = UserId)
        => new()
        {
            Id = "MSG-GROUP", Detail = detail, IsGroup = true, GroupOpenId = "GROUP-1", OpenId = "GROUP-1",
            AuthorOpenId = "MEMBER", FunGameUID = userId, Timestamp = "2026-11-12 00:00:00"
        };

    private static async Task<string> RouteAsync(CommandRouter router, string command)
        => (await RouteReplyAsync(router, command)).Markdown?.Content ?? "";

    private static async Task<BotReply> RouteReplyAsync(CommandRouter router, string command)
    {
        BotReply? reply = await router.RouteAsync(Message(command), new OtherData());
        Assert.NotNull(reply);
        return reply!;
    }

    /// <summary>以管理员身份发命令（<c>requiredRole: BotRole.Admin</c> 的命令要用它）。</summary>
    private static async Task<string> RouteAsAdminAsync(CommandRouter router, string command)
    {
        ThirdPartyMessage message = Message(command);
        message.Principal = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, BotRole.Admin.ToString())],
            "test"));
        BotReply? reply = await router.RouteAsync(message, new OtherData());
        Assert.NotNull(reply);
        return reply!.Markdown?.Content ?? reply.Text ?? "";
    }

    private static ThirdPartyMessage Message(string detail, long userId = UserId)
        => new()
        {
            Id = "MSG-P1", Detail = detail, IsGroup = false, OpenId = "USER",
            AuthorOpenId = "USER", FunGameUID = userId, Timestamp = "2026-11-10 00:00:00"
        };

    private sealed class GameplayCommandDatabase : IDisposable
    {
        public SqliteConnection Connection { get; }
        public ServiceProvider Provider { get; }
        public CommandDependencies Dependencies { get; }

        /// <param name="clock">
        /// 需要稳定日期/钟点的用例传假时钟（默认走系统时间）。
        /// 例：探索许可在午/晚餐时段有 +30 的加成，用真时钟会让「剩余 55」这类断言在 11–14、17–20 点随机失败。
        /// </param>
        public GameplayCommandDatabase(IGameClock? clock = null)
        {
            FunGameRuntime.EnsureInitialized();
            Connection = new SqliteConnection("Data Source=:memory:");
            Connection.Open();
            ServiceCollection services = new();
            services.AddLogging();
            services.AddMemoryCache();
            services.AddDbContext<BotDbContext>(options => options.UseSqlite(Connection));
            services.AddSingleton(Options.Create(new ServerOptions()));
            services.AddSingleton(Options.Create(new DatabaseOptions { ApplyMigrationsOnStartup = false }));
            services.AddSingleton<IUserDirectory, UserDirectory>();
            services.AddSingleton<IUserSessionService, UserSessionService>();
            services.AddGameplayRuntime(clock: clock);
            services.AddSingleton<IPlayerService, PlayerService>();
            services.AddSingleton<IEconomyService, EconomyService>();
            services.AddSingleton<IRoomService, RoomService>();
            services.AddSingleton<IClubService, ClubService>();
            services.AddSingleton<IMailService, MailService>();
            services.AddSingleton<IActivityService, ActivityService>();
            services.AddSingleton<IExploreService, ExploreService>();
            services.AddSingleton<IQuestBoardService, QuestBoardService>();
            services.AddSingleton<IForgeService, ForgeService>();
            services.AddSingleton<ISnapshotService, SnapshotService>();
            services.AddSingleton<IAdminService, AdminService>();
            services.AddSingleton<ISimulationStatisticsStore, EfSimulationStatisticsStore>();
            services.AddSingleton<FunGameQueryService>();
            Provider = services.BuildServiceProvider();
            using IServiceScope scope = Provider.CreateScope();
            scope.ServiceProvider.GetRequiredService<BotDbContext>().Database.EnsureCreated();

            Dependencies = new CommandDependencies(
                Provider.GetRequiredService<FunGameQueryService>(), null!, null!,
                Provider.GetRequiredService<IUserSessionService>(),
                Provider.GetRequiredService<IPlayerService>(),
                Provider.GetRequiredService<IEconomyService>(),
                Provider.GetRequiredService<IRoomService>(),
                Provider.GetRequiredService<IClubService>(),
                Provider.GetRequiredService<IMailService>(),
                Provider.GetRequiredService<IActivityService>(),
                Provider.GetRequiredService<IExploreService>(),
                Provider.GetRequiredService<IQuestBoardService>(),
                Provider.GetRequiredService<IForgeService>(),
                Provider.GetRequiredService<ISnapshotService>(),
                Provider.GetRequiredService<IAdminService>(),
                null!,                       // 备份：这组用例不碰，留空
                NullLogger.Instance);
        }

        public CommandRouter CreateRouter() => new(
            CommandCatalog.Build(Dependencies), Dependencies,
            Provider.GetRequiredService<IServiceScopeFactory>(),
            Provider.GetRequiredService<IMemoryCache>(),
            NullLogger<CommandRouter>.Instance);

        public void Dispose()
        {
            Provider.Dispose();
            Connection.Dispose();
        }
    }
}

namespace CmdForTest.Core;

/// <summary>界面与用户可见提示的语言。</summary>
public enum UiLanguage
{
    Chinese,
    English,
}

/// <summary>
/// 中英文切换入口（界面、校验提示、脚本错误、终端提示均从这里取当前语言文本）。
/// 默认中文；启动时不会持久化语言选择。
/// </summary>
public static class UiText
{
    public static UiLanguage Language { get; set; } = UiLanguage.Chinese;

    public static bool IsEnglish => Language == UiLanguage.English;

    public static string Pick(string chinese, string english) => IsEnglish ? english : chinese;
}

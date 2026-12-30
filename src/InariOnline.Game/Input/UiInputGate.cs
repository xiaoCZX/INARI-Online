using System;

namespace InariOnline.Game.Input
{
    /// <summary>
    /// 鼠标点击劫持闸门：模组 UI（NetRunner）在每个输入事件发生时实时判定指针是否位于联机面板/设置/输入弹窗/左上入口按钮上。
    /// 命中时游戏侧不响应鼠标攻击/投掷与底层 UI 点击；留言板（无边框/背景）不加入命中区域，点击自然穿透给游戏。
    /// </summary>
    public static class UiInputGate
    {
        /// <summary>指针位于需要劫持鼠标的联机 UI 上（不含留言板）。</summary>
        public static Func<bool> IsPointerOverPanel;
        /// <summary>鼠标左键本帧按下且位于劫持区域（用于屏蔽 MS_Attack / 游戏 UI 点击）。</summary>
        public static Func<bool> LeftClickHijacked;
        /// <summary>鼠标右键本帧按下且位于劫持区域（用于屏蔽 MS_Throw）。</summary>
        public static Func<bool> RightClickHijacked;

        public static bool PointerOverPanel => TryCheck(IsPointerOverPanel);
        public static bool LeftHijacked => TryCheck(LeftClickHijacked);
        public static bool RightHijacked => TryCheck(RightClickHijacked);

        private static bool TryCheck(Func<bool> check)
        {
            try { return check?.Invoke() == true; }
            catch (Exception) { return false; }
        }
    }
}

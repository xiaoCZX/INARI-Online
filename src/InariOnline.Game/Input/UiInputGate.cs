using System;

namespace InariOnline.Game.Input
{
    /// <summary>
    /// 联机界面与游戏输入补丁共享的文本输入状态和指针命中判定。
    /// </summary>
    public static class UiInputGate
    {
        private static int _textInputHoldCount;

        /// <summary>指针位于需要接收鼠标的联机控件上。</summary>
        public static Func<bool> IsPointerOverPanel;
        /// <summary>鼠标左键本帧按下且位于劫持区域（用于屏蔽 MS_Attack / 游戏 UI 点击）。</summary>
        public static Func<bool> LeftClickHijacked;
        /// <summary>鼠标右键本帧按下且位于劫持区域（用于屏蔽 MS_Throw）。</summary>
        public static Func<bool> RightClickHijacked;

        public static bool PointerOverPanel => TryCheck(IsPointerOverPanel);
        public static bool LeftHijacked => TryCheck(LeftClickHijacked);
        public static bool RightHijacked => TryCheck(RightClickHijacked);
        public static bool TextInputActive => _textInputHoldCount > 0;

        /// <summary>
        /// 获取一层文本输入锁。每个持有者在 Unity 主线程释放自己的锁。
        /// </summary>
        public static IDisposable TextInputHold()
        {
            _textInputHoldCount++;
            return new TextInputLease();
        }

        public static bool ShouldCaptureTextInput(bool windowActive, bool editorOpen, bool steamPending, bool closingFrame) =>
            steamPending || (windowActive && (editorOpen || closingFrame));

        public static bool ShouldBlockChatPointer(bool editing, bool overInput, bool overEntry) => editing ? overInput : overEntry;

        private sealed class TextInputLease : IDisposable
        {
            private bool _released;

            public void Dispose()
            {
                if (_released) return;
                _released = true;
                _textInputHoldCount--;
            }
        }

        private static bool TryCheck(Func<bool> check)
        {
            try { return check?.Invoke() == true; }
            catch (Exception) { return false; }
        }
    }
}

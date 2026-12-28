using System;

namespace InariOnline.Core.Rules
{
    public enum CoopBalanceMode
    {
        /// <summary>固定增幅：无论几名玩家，都使用同一个增幅值。</summary>
        Fixed = 1,
        /// <summary>按额外玩家数增幅：每多加入 1 名玩家（客人），增加一份增幅（× (玩家数 − 1)）。</summary>
        PerAdditionalPlayer = 2
    }

    public enum CoopBonusUnit
    {
        /// <summary>百分比增幅：最终值 = 基础值 × (1 + 增幅 / 100)。</summary>
        Percent = 1,
        /// <summary>固定数值增幅：最终值 = 基础值 + 增幅。</summary>
        Flat = 2
    }

    public readonly struct CoopStatBonus
    {
        public CoopBonusUnit Unit { get; }
        public float HealthBonus { get; }
        public float PoiseBonus { get; }
        public CoopStatBonus(CoopBonusUnit unit, float healthBonus, float poiseBonus)
        {
            Unit = unit; HealthBonus = healthBonus; PoiseBonus = poiseBonus;
        }
    }

    /// <summary>
    /// 联机平衡（可选，默认关闭）：开启后由房主设置对怪物“血量”和“韧性条（Poise）”的增幅。
    /// 可选“固定值”或“每加入一人增幅多少”；每项可独立选择百分比或固定数值。
    /// 例（默认示例值）：每人 血量 +50% / 韧性 +25%，2 人时怪物血量 ×1.5、韧性 ×1.25。
    /// </summary>
    public sealed class CoopBalanceOptions
    {
        public bool Enabled { get; set; } = false;
        public CoopBalanceMode Mode { get; set; } = CoopBalanceMode.PerAdditionalPlayer;
        public CoopBonusUnit HealthUnit { get; set; } = CoopBonusUnit.Percent;
        public CoopBonusUnit PoiseUnit { get; set; } = CoopBonusUnit.Percent;

        public float FixedHealthBonus { get; set; } = 0f;
        public float FixedPoiseBonus { get; set; } = 0f;
        public float HealthBonusPerAdditionalPlayer { get; set; } = 50f;
        public float PoiseBonusPerAdditionalPlayer { get; set; } = 25f;

        public CoopStatBonus ComputeBonus(int playerCount)
        {
            if (!Enabled) return new CoopStatBonus(HealthUnit, 0f, 0f);
            int extra = Math.Max(0, playerCount - 1);
            float hp = Mode == CoopBalanceMode.Fixed ? FixedHealthBonus : HealthBonusPerAdditionalPlayer * extra;
            float poise = Mode == CoopBalanceMode.Fixed ? FixedPoiseBonus : PoiseBonusPerAdditionalPlayer * extra;
            return new CoopStatBonus(HealthUnit, hp, poise);
        }

        public float ApplyHealth(float baseHealth, int playerCount) => Apply(baseHealth, ComputeBonus(playerCount).HealthBonus, HealthUnit);
        public float ApplyPoise(float basePoise, int playerCount) => Apply(basePoise, ComputeBonus(playerCount).PoiseBonus, PoiseUnit);

        private float Apply(float baseValue, float bonus, CoopBonusUnit unit)
        {
            if (!Enabled) return baseValue;
            return unit == CoopBonusUnit.Percent ? baseValue * (1f + bonus / 100f) : baseValue + bonus;
        }

        public string Describe(int playerCount)
        {
            if (!Enabled) return "关闭";
            var b = ComputeBonus(playerCount);
            string hp = HealthUnit == CoopBonusUnit.Percent ? $"+{b.HealthBonus:0.#}%" : $"+{b.HealthBonus:0.#}";
            string poise = PoiseUnit == CoopBonusUnit.Percent ? $"+{b.PoiseBonus:0.#}%" : $"+{b.PoiseBonus:0.#}";
            string mode = Mode == CoopBalanceMode.Fixed ? "固定" : $"每多 1 人（当前 {Math.Max(1, playerCount)} 人）";
            return $"开启（{mode}）：怪物血量 {hp}，韧性条 {poise}";
        }
    }
}

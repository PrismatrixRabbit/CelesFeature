using Verse;

namespace CelesFeature
{
    // 扇形/圆形爆炸参数载体。
    // 挂载位置：
    //  · DamageDef（重力锤 Celes_MaulBlunt）——自定义 Verb Celes_Verb_MeleeAreaDamage 读取；
    //  · ThingDef（扇形/爆炸弹丸）——弹丸 Impact 读取。
    // 口径：中心不后移；无 ignoreInstigator / 墙体开关 / 中心后移字段；
    //       ignoredThings 只由 excludePrimaryTarget 生成，不自动忽略 instigator。
    public class Celes_FanExplosionExtension : DefModExtension
    {
        public DamageDef damageDef;
        public int damageAmount = -1;
        public float armorPenetration = -1f;
        public float radius;

        // 半角（度）；<= 0 表示圆形（affectedAngle = null）。
        public float halfAngleDegrees;

        public bool damageFalloff;
        public bool excludePrimaryTarget;
        public bool doVisualEffects = true;
        public bool doSoundEffects = true;
        public float screenShakeFactor = 1f;
        public SoundDef explosionSound;
        public float propagationSpeed = 1f;
    }
}

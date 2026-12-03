using Unity.Netcode.Components;
using UnityEngine;

namespace Unity.Multiplayer.Samples.Utilities.ClientAuthority
{
    /// <summary>
    /// Used for syncing a transform with client side changes. This includes host. Pure server as owner isn't supported by this. Please use NetworkTransform
    /// for transforms that'll always be owned by the server.
    /// </summary>
    [DisallowMultipleComponent]
    public class ClientNetworkTransform : NetworkTransform
    {
        /// <summary>
        /// Used to determine who can write to this transform. Owner client only.
        /// This imposes state to the server. This is putting trust on your clients. Make sure no security-sensitive features use this transform.
        /// </summary>
        protected override bool OnIsServerAuthoritative()
        {
            return false;
        }

        protected override void Awake()
        {
            base.Awake();

            ConfigureNetworkSmoothing();
        }

        public override void OnNetworkSpawn()
        {
            base.OnNetworkSpawn();

            ConfigureNetworkSmoothing();
        }

        /// <summary>
        /// 网络平滑配置。这几项直接决定【远端玩家看起来顺不顺】，改动前请先读注释。
        /// </summary>
        private void ConfigureNetworkSmoothing()
        {
            // 【最关键的一项】位移更新改走【不可靠】通道。
            //
            // NGO 默认 UseUnreliableDeltas = false，于是 NetworkTransform 每一帧都用
            // ReliableSequenced 发送（见 NetworkTransform.cs 里那句
            // "If not using UseUnreliableDeltas, then always use reliable fragmented sequenced"）。
            // 【可靠有序】意味着：一旦丢包，后面所有位置更新都会被阻塞等待重传，
            // 重传成功后一次性涌入多个旧状态 —— 表现就是：
            //     几百毫秒卡住不动 -> 突然瞬移 -> 再次卡住
            // 走 UDP 中继时丢包很常见，所以在联机项目里这个默认值基本必须改。
            //
            // 打开之后：普通帧走不可靠通道，丢了就跳过，由插值补上；
            // 传送/同步这类关键帧 NGO 内部仍会自动改用可靠通道（见同一段代码）。
            UseUnreliableDeltas = true;

            // 插值必须开着，否则不可靠通道丢包时远端会直接跳，没有平滑过渡。
            Interpolate = true;
        }
    }
}

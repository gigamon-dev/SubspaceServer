using SS.Utilities;
using System.Runtime.InteropServices;

namespace SS.Packets.Billing
{
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public readonly struct S2B_ServerCapabilities
    {
        #region Static Members

        public static readonly int Length = Marshal.SizeOf<S2B_ServerCapabilities>();

        #endregion

        public readonly byte Type;
        private readonly uint bitField;

        public S2B_ServerCapabilities(bool multiCastChat, bool supportDemographics, bool supportsBanEnforcement, bool supportsSessionReattach,
                                      bool supportsUserPacketChat = false)
        {
            Type = (byte)S2BPacketType.ServerCapabilities;
            bitField = 0;
            MultiCastChat = multiCastChat;
            SupportDemographics = supportDemographics;
            SupportsBanEnforcement = supportsBanEnforcement;
            SupportsSessionReattach = supportsSessionReattach;
            SupportsUserPacketChat = supportsUserPacketChat;
        }

        #region Helper Properties

        private uint BitField
        {
            readonly get => LittleEndianConverter.Convert(bitField);
            init => bitField = LittleEndianConverter.Convert(value);
        }

        private const uint MultiCastChatMask = 0b00000001;
        private const uint SupportDemographicsMask = 0b00000010;
        private const uint SupportsBanEnforcementMask = 0b00000100;
        private const uint SupportsSessionReattachMask = 0b00001000;
        // 0b00010000, 0b00100000 and 0b01000000 are used by extensions in the QS billing server (UTF-8 text, ticket
        // login and account identity).
        private const uint SupportsUserPacketChatMask = 0b10000000;

        /// <summary>
        /// Whether the zone passes a chat packet (<c>S2C 0x07</c>, any chat type) that the billing server wraps in a
        /// <see cref="B2SPacketType.UserPacket"/> on to the player as it is.
        /// </summary>
        /// <remarks>
        /// This is an extension. Zones otherwise pass on only the ban text (<c>S2C 0x31</c>), so a billing server
        /// that wants to send, say, a red warning needs to know which zones will deliver it, and send others plain
        /// text instead. A billing server that does not know about it never sends a wrapped chat packet.
        /// </remarks>
        public bool SupportsUserPacketChat
        {
            readonly get => (BitField & SupportsUserPacketChatMask) != 0;
            init
            {
                if (value)
                    BitField |= SupportsUserPacketChatMask;
                else
                    BitField &= ~SupportsUserPacketChatMask;
            }
        }

        public bool MultiCastChat
        {
            readonly get => (BitField & MultiCastChatMask) != 0;
            init
            {
                if (value)
                    BitField |= MultiCastChatMask;
                else
                    BitField &= ~MultiCastChatMask;
            }
        }

        public bool SupportDemographics
        {
            readonly get => (BitField & SupportDemographicsMask) != 0;
            init
            {
                if (value)
                    BitField |= SupportDemographicsMask;
                else
                    BitField &= ~SupportDemographicsMask;
            }
        }

        /// <summary>
        /// Whether the zone enforces the restriction bans that the billing server delegates to it
        /// with <see cref="B2S_PlayerRestrictions"/>.
        /// </summary>
        /// <remarks>
        /// This is an extension that not every billing server knows about. One that doesn't simply
        /// never sends <see cref="B2SPacketType.PlayerRestrictions"/>, so advertising it is safe.
        /// </remarks>
        public bool SupportsBanEnforcement
        {
            readonly get => (BitField & SupportsBanEnforcementMask) != 0;
            init
            {
                if (value)
                    BitField |= SupportsBanEnforcementMask;
                else
                    BitField &= ~SupportsBanEnforcementMask;
            }
        }

        /// <summary>
        /// Whether the zone can take back its players' sessions after the connection to the billing
        /// server is lost and restored, and understands <see cref="B2S_BillerCapabilities"/>.
        /// </summary>
        /// <remarks>
        /// This is an extension that not every billing server knows about. One that doesn't simply
        /// never sends <see cref="B2SPacketType.BillerCapabilities"/>, so advertising it is safe.
        /// A billing server that does know about it only keeps sessions for a zone that set this
        /// before logging its players in.
        /// </remarks>
        public bool SupportsSessionReattach
        {
            readonly get => (BitField & SupportsSessionReattachMask) != 0;
            init
            {
                if (value)
                    BitField |= SupportsSessionReattachMask;
                else
                    BitField &= ~SupportsSessionReattachMask;
            }
        }

        #endregion
    }
}

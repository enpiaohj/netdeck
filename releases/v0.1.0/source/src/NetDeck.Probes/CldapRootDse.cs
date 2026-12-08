using System.Formats.Asn1;
using NetDeck.Domain;

namespace NetDeck.Probes;

/// <summary>不带凭据的无连接 LDAP RootDSE 查询与应答检查。</summary>
public static class CldapRootDse
{
    private static Asn1Tag Application(int tag) => new(TagClass.Application, tag, true);

    private enum SearchScope { BaseObject }
    private enum DerefAliases { Never }

    public static byte[] CreateQuery(int messageId)
    {
        var writer = new AsnWriter(AsnEncodingRules.BER);
        using (writer.PushSequence())
        {
            writer.WriteInteger(messageId);
            using (writer.PushSequence(Application(3)))
            {
                writer.WriteOctetString([]); // RootDSE 的基准 DN 为空。
                writer.WriteEnumeratedValue(SearchScope.BaseObject);
                writer.WriteEnumeratedValue(DerefAliases.Never);
                writer.WriteInteger(1);
                writer.WriteInteger(0);
                writer.WriteBoolean(false);
                writer.WriteOctetString("objectClass"u8, new Asn1Tag(TagClass.ContextSpecific, 7));
                using (writer.PushSequence()) writer.WriteOctetString("supportedLDAPVersion"u8);
            }
        }
        return writer.Encode();
    }

    public static (ProtocolOutcome Outcome, string Detail) ClassifyReply(ReadOnlyMemory<byte> response, int messageId)
    {
        try
        {
            var reader = new AsnReader(response, AsnEncodingRules.BER);
            var hasEntry = false;
            while (reader.HasData)
            {
                var message = reader.ReadSequence();
                if (!message.TryReadInt32(out var id) || id != messageId) break;
                if (message.PeekTag() == Application(4))
                {
                    var entry = message.ReadSequence(Application(4));
                    hasEntry = entry.ReadOctetString().Length == 0;
                    var attributes = entry.ReadSequence();
                    while (attributes.HasData)
                    {
                        var attribute = attributes.ReadSequence();
                        attribute.ReadOctetString();
                        var values = attribute.ReadSetOf(skipSortOrderValidation: true);
                        while (values.HasData) values.ReadOctetString();
                        attribute.ThrowIfNotEmpty();
                    }
                    entry.ThrowIfNotEmpty();
                    if (message.HasData) message.ReadEncodedValue(); // LDAP 控制项（可选）。
                    message.ThrowIfNotEmpty();
                    continue;
                }
                var done = message.ReadSequence(Application(5));
                var result = done.ReadEnumeratedBytes();
                done.ReadOctetString(); // matchedDN
                done.ReadOctetString(); // diagnosticMessage
                if (done.HasData) done.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 3, true)); // referral
                done.ThrowIfNotEmpty();
                if (message.HasData) message.ReadEncodedValue();
                message.ThrowIfNotEmpty();
                reader.ThrowIfNotEmpty();
                if (result.Length != 1) break;
                if (result.Span[0] != 0)
                    return (ProtocolOutcome.ServiceError, $"CLDAP 已应答，RootDSE 查询返回错误（LDAP 结果码 {result.Span[0]}）。");
                if (hasEntry) return (ProtocolOutcome.Success, "CLDAP RootDSE 查询成功。");
            }
        }
        catch (AsnContentException) { /* 保留已收到应答的传输层观察，协议校验失败。 */ }
        return (ProtocolOutcome.ProtocolError, "收到 UDP 应答，内容未通过 CLDAP RootDSE 校验。");
    }
}

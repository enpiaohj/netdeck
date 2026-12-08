using System.Formats.Asn1;
using System.Text;

namespace NetDeck.Listener;

/// <summary>固定用途的诊断应答，不执行查询，也不提供目录、认证或时间服务。</summary>
internal static class DiagnosticUdpReply
{
    public static byte[]? Create(int port, ReadOnlyMemory<byte> request)
    {
        if (request.Length is < 12 or > 4096) return null;
        var reply = port switch
        {
            53 => Dns(request.Span),
            88 => Kerberos(request),
            123 => Ntp(request.Span),
            389 => Cldap(request),
            _ => null,
        };
        return reply?.Length <= request.Length ? reply : null;
    }

    private static byte[]? Dns(ReadOnlySpan<byte> query)
    {
        // 只接受标准的单问题查询。区段计数与未压缩问题必须吻合。
        if ((query[2] & 0xFE) != 0 || (query[3] & 0xCF) != 0 || query[4] != 0 || query[5] != 1
            || query[6..12].ContainsAnyExcept((byte)0)) return null;

        var offset = 12;
        while (offset < query.Length)
        {
            var length = query[offset++];
            if (length == 0)
            {
                if (offset + 4 != query.Length || offset > 267) return null;
                var reply = query.ToArray();
                reply[2] = (byte)(0x80 | (query[2] & 1));
                reply[3] = 5; // REFUSED
                return reply;
            }
            if (length > 63 || offset + length >= query.Length) return null;
            offset += length;
        }
        return null;
    }

    private static byte[]? Ntp(ReadOnlySpan<byte> query)
    {
        var version = (query[0] >> 3) & 7;
        if (query.Length != 48 || (query[0] & 7) != 3 || version is not (3 or 4)) return null;
        var reply = new byte[48];
        reply[0] = (byte)(0xC4 | (version << 3)); // 未同步的服务端诊断回应，stratum 0
        "DENY"u8.CopyTo(reply.AsSpan(12));
        query[40..48].CopyTo(reply.AsSpan(24));
        return reply;
    }

    private static byte[]? Cldap(ReadOnlyMemory<byte> query)
    {
        try
        {
            var reader = new AsnReader(query, AsnEncodingRules.BER);
            var message = reader.ReadSequence();
            if (!message.TryReadInt32(out var id) || id <= 0) return null;
            var search = message.ReadSequence(Application(3));
            search.ReadOctetString(); // baseObject
            search.ReadEnumeratedBytes(); // scope
            search.ReadEnumeratedBytes(); // derefAliases
            search.ReadInteger(); // sizeLimit
            search.ReadInteger(); // timeLimit
            search.ReadBoolean(); // typesOnly
            var filter = search.PeekTag();
            if (filter.TagClass != TagClass.ContextSpecific || filter.TagValue > 9) return null;
            search.ReadEncodedValue();
            var attributes = search.ReadSequence();
            while (attributes.HasData) attributes.ReadOctetString();
            search.ThrowIfNotEmpty();
            message.ThrowIfNotEmpty();
            reader.ThrowIfNotEmpty();

            var reply = new AsnWriter(AsnEncodingRules.DER);
            using (reply.PushSequence())
            {
                reply.WriteInteger(id);
                using (reply.PushSequence(Application(5)))
                {
                    reply.WriteEnumeratedValue(LdapResult.UnwillingToPerform);
                    reply.WriteOctetString([]); // matchedDN
                    reply.WriteOctetString([]); // diagnosticMessage
                }
            }
            return reply.Encode();
        }
        catch (AsnContentException) { return null; }
    }

    private enum LdapResult { UnwillingToPerform = 53 }

    private static byte[]? Kerberos(ReadOnlyMemory<byte> query)
    {
        try
        {
            var reader = new AsnReader(query, AsnEncodingRules.BER);
            var tag = reader.PeekTag();
            if (tag.TagClass != TagClass.Application || tag.TagValue is not (10 or 12)) return null;
            var envelope = reader.ReadSequence(Application(tag.TagValue));
            var message = envelope.ReadSequence();
            if (!ReadInt(message, 1, 5) || !ReadInt(message, 2, tag.TagValue)) return null;
            SkipOptional(message, 3); // padata
            var bodyWrapper = message.ReadSequence(Context(4));
            var body = bodyWrapper.ReadSequence();
            var options = body.ReadSequence(Context(0));
            if (options.ReadBitString(out _).Length < 4) return null;
            options.ThrowIfNotEmpty();
            SkipOptional(body, 1); // cname
            var realm = body.ReadSequence(Context(2));
            if (!realm.PeekTag().HasSameClassAndValue(new Asn1Tag(UniversalTagNumber.GeneralString))) return null;
            realm.ReadEncodedValue();
            realm.ThrowIfNotEmpty();
            SkipOptional(body, 3); // sname
            SkipOptional(body, 4); // from
            var till = body.ReadSequence(Context(5));
            till.ReadGeneralizedTime();
            till.ThrowIfNotEmpty();
            SkipOptional(body, 6); // rtime
            var nonce = body.ReadSequence(Context(7));
            if (!nonce.TryReadUInt32(out _)) return null;
            nonce.ThrowIfNotEmpty();
            var typesWrapper = body.ReadSequence(Context(8));
            var types = typesWrapper.ReadSequence();
            if (!types.HasData) return null;
            while (types.HasData)
                if (!types.TryReadInt32(out _)) return null;
            typesWrapper.ThrowIfNotEmpty();
            SkipOptional(body, 9); // addresses
            SkipOptional(body, 10); // enc-authorization-data
            SkipOptional(body, 11); // additional-tickets
            body.ThrowIfNotEmpty();
            bodyWrapper.ThrowIfNotEmpty();
            message.ThrowIfNotEmpty();
            envelope.ThrowIfNotEmpty();
            reader.ThrowIfNotEmpty();

            var reply = new AsnWriter(AsnEncodingRules.DER);
            using (reply.PushSequence(Application(30)))
            using (reply.PushSequence())
            {
                WriteInt(reply, 0, 5);
                WriteInt(reply, 1, 30);
                var now = DateTimeOffset.UtcNow;
                using (reply.PushSequence(Context(4))) reply.WriteGeneralizedTime(now, omitFractionalSeconds: true);
                WriteInt(reply, 5, (int)(now.Ticks % TimeSpan.TicksPerSecond / 10));
                WriteInt(reply, 6, 60); // KRB_ERR_GENERIC
                using (reply.PushSequence(Context(9))) WriteKerberosString(reply, "NETDECK.INVALID");
                using (reply.PushSequence(Context(10)))
                using (reply.PushSequence())
                {
                    WriteInt(reply, 0, 1);
                    using (reply.PushSequence(Context(1)))
                    using (reply.PushSequence()) WriteKerberosString(reply, "netdeck");
                }
            }
            return reply.Encode();
        }
        catch (AsnContentException) { return null; }
    }

    private static Asn1Tag Context(int number) => new(TagClass.ContextSpecific, number, isConstructed: true);
    private static Asn1Tag Application(int number) => new(TagClass.Application, number, isConstructed: true);

    private static void SkipOptional(AsnReader reader, int tag)
    {
        if (reader.HasData && reader.PeekTag() == Context(tag)) reader.ReadEncodedValue();
    }

    private static bool ReadInt(AsnReader reader, int tag, int expected)
    {
        var field = reader.ReadSequence(Context(tag));
        return field.TryReadInt32(out var value) && value == expected && !field.HasData;
    }

    private static void WriteInt(AsnWriter writer, int tag, int value)
    {
        using (writer.PushSequence(Context(tag))) writer.WriteInteger(value);
    }

    private static void WriteKerberosString(AsnWriter writer, string ascii)
    {
        // AsnWriter 没有 GeneralString 编码器。这里仅写固定的短 ASCII 字面量。
        var encoded = new byte[2 + ascii.Length];
        encoded[0] = (byte)UniversalTagNumber.GeneralString;
        encoded[1] = (byte)ascii.Length;
        Encoding.ASCII.GetBytes(ascii, encoded.AsSpan(2));
        writer.WriteEncodedValue(encoded);
    }
}

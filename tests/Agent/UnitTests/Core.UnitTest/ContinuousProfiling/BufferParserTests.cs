// Copyright 2020 New Relic, Inc. All rights reserved.
// SPDX-License-Identifier: Apache-2.0

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using NewRelic.Agent.Core.ContinuousProfiling;
using NUnit.Framework;

namespace NewRelic.Agent.Core.UnitTest.ContinuousProfiling;

[TestFixture]
public class BufferParserTests
{
    private const byte StartBatch = 0x01, StartSample = 0x02, EndBatch = 0x06, BatchStats = 0x07;

    private static void WriteShort(MemoryStream s, short v) { s.WriteByte((byte)(v >> 8)); s.WriteByte((byte)v); }
    private static void WriteLong(MemoryStream s, long v) { for (var i = 7; i >= 0; i--) s.WriteByte((byte)(v >> (i * 8))); }
    private static void WriteString(MemoryStream s, string v)
    {
        var bytes = Encoding.Unicode.GetBytes(v); // UTF-16LE
        WriteShort(s, (short)v.Length);
        s.Write(bytes, 0, bytes.Length);
    }

    private static byte[] OneSampleBatch(string thread, long osId, long tHigh, long tLow, long span, string[] framesLeafFirst)
    {
        using var s = new MemoryStream();
        s.WriteByte(StartBatch); s.WriteByte(1); WriteLong(s, 123456789L); // version + timestamp
        s.WriteByte(StartSample);
        WriteString(s, thread); WriteLong(s, osId); WriteLong(s, tHigh); WriteLong(s, tLow); WriteLong(s, span);
        short next = 1;
        foreach (var f in framesLeafFirst) { WriteShort(s, (short)-next); WriteString(s, f); next++; } // all new defs
        WriteShort(s, 0); // end of frames
        s.WriteByte(EndBatch);
        return s.ToArray();
    }

    [Test]
    public void Parse_single_sample_yields_thread_frames_and_context()
    {
        var buf = OneSampleBatch("worker-1", 4242, 0x11, 0x22, 0x33, new[] { "A.B.Leaf()", "A.B.Root()" });
        var samples = BufferParser.Parse(buf, buf.Length);

        Assert.That(samples, Has.Count.EqualTo(1));
        var s = samples[0];
        Assert.Multiple(() =>
        {
            Assert.That(s.ThreadName, Is.EqualTo("worker-1"));
            Assert.That(s.OsThreadId, Is.EqualTo(4242));
            Assert.That(s.TraceIdHigh, Is.EqualTo(0x11));
            Assert.That(s.TraceIdLow, Is.EqualTo(0x22));
            Assert.That(s.SpanId, Is.EqualTo(0x33));
            Assert.That(s.Frames, Is.EqualTo(new[] { "A.B.Leaf()", "A.B.Root()" }));
        });
    }

    [Test]
    public void Parse_back_reference_reuses_interned_frame()
    {
        using var ms = new MemoryStream();
        ms.WriteByte(StartBatch); ms.WriteByte(1); WriteLong(ms, 1L);
        // sample 1 defines frame -1
        ms.WriteByte(StartSample); WriteString(ms, "t1"); WriteLong(ms, 1); WriteLong(ms, 0); WriteLong(ms, 0); WriteLong(ms, 0);
        WriteShort(ms, -1); WriteString(ms, "Shared.Frame()"); WriteShort(ms, 0);
        // sample 2 back-references code 1
        ms.WriteByte(StartSample); WriteString(ms, "t2"); WriteLong(ms, 2); WriteLong(ms, 0); WriteLong(ms, 0); WriteLong(ms, 0);
        WriteShort(ms, 1); WriteShort(ms, 0);
        ms.WriteByte(EndBatch);
        var buf = ms.ToArray();

        var samples = BufferParser.Parse(buf, buf.Length);
        Assert.That(samples[1].Frames, Is.EqualTo(new[] { "Shared.Frame()" }));
    }

    [Test]
    public void Parse_truncated_buffer_returns_completed_samples_without_throwing()
    {
        var buf = OneSampleBatch("worker", 1, 0, 0, 0, new[] { "F()" });
        // `length` cuts off exactly at the frame terminator + EndBatch (the last 3 bytes), so the
        // one sample never finishes reading -- it must not throw out to the caller, and since the
        // physical array still holds those 3 bytes past `length`, this also proves the reader
        // won't cross the logical bound to complete it anyway.
        var samples = BufferParser.Parse(buf, buf.Length - 3);
        Assert.That(samples, Is.Empty); // no throw; incomplete sample discarded, not fabricated
    }

    [Test]
    public void Parse_logical_length_shorter_than_buffer_stops_before_reading_stale_bytes()
    {
        // The physical array is a complete, valid batch -- only `length` is short, cutting off
        // partway through the thread name's own string bytes. Everything past that cut point is
        // physically present (the sample's remaining fields), so a field reader that bound-checks
        // only against the array -- not against `length` -- would happily read through the cut and
        // fabricate a corrupted name instead of stopping. Position derivation: StartBatch(1) +
        // version(1) + timestamp(8) + StartSample(1) + charCount header(2) = 13 bytes before the
        // name's own UTF-16 bytes begin; "workername" is 10 chars = 20 bytes, so cutting at +10
        // stops exactly halfway through them.
        var buf = OneSampleBatch("workername", 1, 0, 0, 0, new[] { "F()" });
        const int nameBytesStart = 13;
        var cutLength = nameBytesStart + 10;

        var samples = BufferParser.Parse(buf, cutLength);

        Assert.That(samples, Is.Empty); // truncated before the sample completed; no fabricated name
    }

    [Test]
    public void Parse_string_longer_than_short_MaxValue_decodes_correctly()
    {
        // Regression test: ReadString's length prefix used to be read as a signed short, so a
        // charCount at or above 32768 decoded negative and threw (caught + batch truncated). A
        // ushort read must handle the full 0..65535 range.
        var longName = new string('x', 32769);
        var buf = OneSampleBatch(longName, 1, 0, 0, 0, new[] { "F()" });

        var samples = BufferParser.Parse(buf, buf.Length);

        Assert.That(samples, Has.Count.EqualTo(1));
        Assert.That(samples[0].ThreadName, Is.EqualTo(longName));
    }

    [Test]
    public void Parse_empty_buffer_returns_empty()
    {
        Assert.That(BufferParser.Parse(new byte[0], 0), Is.Empty);
    }

    [Test]
    public void Parse_null_buffer_returns_empty()
    {
        Assert.That(BufferParser.Parse(null, 10), Is.Empty);
    }

    [Test]
    public void Parse_negative_length_returns_empty()
    {
        Assert.That(BufferParser.Parse(new byte[] { StartBatch }, -1), Is.Empty);
    }

    [Test]
    public void Parse_unknown_back_reference_yields_unknown_placeholder()
    {
        using var ms = new MemoryStream();
        ms.WriteByte(StartBatch); ms.WriteByte(1); WriteLong(ms, 1L);
        ms.WriteByte(StartSample); WriteString(ms, "t1"); WriteLong(ms, 1); WriteLong(ms, 0); WriteLong(ms, 0); WriteLong(ms, 0);
        WriteShort(ms, 99); // back-reference to a code that was never defined
        WriteShort(ms, 0);
        ms.WriteByte(EndBatch);
        var buf = ms.ToArray();

        var samples = BufferParser.Parse(buf, buf.Length);
        Assert.That(samples[0].Frames, Is.EqualTo(new[] { "<unknown>" }));
    }

    [Test]
    public void Parse_batch_stats_are_captured_without_affecting_samples()
    {
        using var ms = new MemoryStream();
        ms.WriteByte(StartBatch); ms.WriteByte(1); WriteLong(ms, 1L);
        ms.WriteByte(StartSample); WriteString(ms, "t1"); WriteLong(ms, 1); WriteLong(ms, 0); WriteLong(ms, 0); WriteLong(ms, 0);
        WriteShort(ms, 0); // no frames
        ms.WriteByte(BatchStats);
        WriteLong(ms, 42L); // microsSuspended
        ms.Write(new byte[] { 0, 0, 0, 1 }, 0, 4); // threads
        ms.Write(new byte[] { 0, 0, 0, 2 }, 0, 4); // frames
        ms.Write(new byte[] { 0, 0, 0, 3 }, 0, 4); // skipped
        ms.WriteByte(EndBatch);
        var buf = ms.ToArray();

        var samples = BufferParser.Parse(buf, buf.Length, out var stats);

        Assert.That(samples, Has.Count.EqualTo(1));
        Assert.That(stats, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(stats!.MicrosSuspended, Is.EqualTo(42L));
            Assert.That(stats.Threads, Is.EqualTo(1));
            Assert.That(stats.Frames, Is.EqualTo(2));
            Assert.That(stats.Skipped, Is.EqualTo(3));
        });
    }

    [Test]
    public void Parse_without_batch_stats_yields_null_stats()
    {
        var buf = OneSampleBatch("worker", 1, 0, 0, 0, new[] { "F()" });
        var samples = BufferParser.Parse(buf, buf.Length, out var stats);
        Assert.That(samples, Has.Count.EqualTo(1));
        Assert.That(stats, Is.Null);
    }

    [Test]
    public void Parse_two_arg_overload_still_returns_samples()
    {
        var buf = OneSampleBatch("worker", 1, 0, 0, 0, new[] { "F()" });
        Assert.That(BufferParser.Parse(buf, buf.Length), Has.Count.EqualTo(1));
    }

    [Test]
    public void Parse_unknown_opcode_stops_cleanly()
    {
        using var ms = new MemoryStream();
        ms.WriteByte(StartBatch); ms.WriteByte(1); WriteLong(ms, 1L);
        ms.WriteByte(StartSample); WriteString(ms, "t1"); WriteLong(ms, 1); WriteLong(ms, 0); WriteLong(ms, 0); WriteLong(ms, 0);
        WriteShort(ms, 0); // no frames
        ms.WriteByte(0xFF); // unrecognized opcode
        ms.WriteByte(EndBatch);
        var buf = ms.ToArray();

        var samples = BufferParser.Parse(buf, buf.Length);
        Assert.That(samples, Has.Count.EqualTo(1));
    }

    [Test]
    public void Parse_buffer_truncated_mid_string_throws_internally_and_returns_completed_samples()
    {
        using var ms = new MemoryStream();
        ms.WriteByte(StartBatch); ms.WriteByte(1); WriteLong(ms, 1L);
        ms.WriteByte(StartSample); WriteString(ms, "t1"); WriteLong(ms, 1); WriteLong(ms, 0); WriteLong(ms, 0); WriteLong(ms, 0);
        WriteShort(ms, -1); WriteString(ms, "Frame()");
        var buf = ms.ToArray();
        // truncate mid-way through the frame string bytes so ReadString runs off the end of the array
        var truncated = new byte[buf.Length - 3];
        System.Array.Copy(buf, truncated, truncated.Length);

        var samples = BufferParser.Parse(truncated, truncated.Length);
        Assert.That(samples, Is.Empty); // sample never completed; no throw
    }

    // --- StartBatch timestamp -> sample capture time ---

    private static byte[] TwoBatchesOneSampleEach(long firstTimestampNanos, long secondTimestampNanos, byte version = 1)
    {
        using var ms = new MemoryStream();
        foreach (var ts in new[] { firstTimestampNanos, secondTimestampNanos })
        {
            ms.WriteByte(StartBatch); ms.WriteByte(version); WriteLong(ms, ts);
            ms.WriteByte(StartSample);
            WriteString(ms, "worker"); WriteLong(ms, 1); WriteLong(ms, 0); WriteLong(ms, 0); WriteLong(ms, 0);
            WriteShort(ms, 0); // no frames
        }
        ms.WriteByte(EndBatch);
        return ms.ToArray();
    }

    [Test]
    public void Parse_sample_capture_time_is_the_batch_timestamp_in_milliseconds()
    {
        var buf = OneSampleBatch("worker-1", 1, 0, 0, 0, new[] { "A()" }); // timestamp 123456789 ns

        var samples = BufferParser.Parse(buf, buf.Length);

        Assert.That(samples.Single().CaptureTimeMs, Is.EqualTo(123L));
    }

    [Test]
    public void Parse_each_batch_stamps_its_own_samples()
    {
        var buf = TwoBatchesOneSampleEach(1_700_000_000_000_000_000L, 1_700_000_002_500_999_999L);

        var samples = BufferParser.Parse(buf, buf.Length);

        Assert.Multiple(() =>
        {
            Assert.That(samples, Has.Count.EqualTo(2));
            Assert.That(samples[0].CaptureTimeMs, Is.EqualTo(1_700_000_000_000L));
            Assert.That(samples[1].CaptureTimeMs, Is.EqualTo(1_700_000_002_500L));
        });
    }

    [TestCase(0L)]
    [TestCase(-5L)]
    [TestCase(999_999L)] // under one millisecond
    public void Parse_unusable_batch_timestamp_gives_capture_time_zero(long timestampNanos)
    {
        var buf = TwoBatchesOneSampleEach(timestampNanos, timestampNanos);

        var samples = BufferParser.Parse(buf, buf.Length);

        Assert.That(samples.Select(s => s.CaptureTimeMs), Is.All.EqualTo(0L));
    }

    // --- batch v2 OnCpu flag ---

    private static byte[] Int64BE(long v)
    {
        var bytes = new byte[8];
        for (var i = 0; i < 8; i++) bytes[i] = (byte)(v >> ((7 - i) * 8));
        return bytes;
    }

    private static byte[] ShortBE(short v) => new[] { (byte)(v >> 8), (byte)v };

    private static byte[] Utf16Str(string v)
    {
        var b = new List<byte>();
        b.AddRange(ShortBE((short)v.Length));
        b.AddRange(Encoding.Unicode.GetBytes(v)); // UTF-16LE
        return b.ToArray();
    }

    private static byte[] BuildV2Batch(bool onCpu)
    {
        var b = new List<byte>();
        b.Add(0x01);                 // StartBatch
        b.Add(0x02);                 // version = 2
        b.AddRange(Int64BE(123L));   // timestamp
        b.Add(0x02);                 // StartSample
        b.AddRange(Utf16Str("t1"));  // thread name
        b.AddRange(Int64BE(4242L));  // osThreadId
        b.AddRange(Int64BE(0L));     // traceHigh
        b.AddRange(Int64BE(0L));     // traceLow
        b.AddRange(Int64BE(0L));     // spanId
        b.Add((byte)(onCpu ? 1 : 0));// OnCpu (v2 only)
        b.AddRange(ShortBE(-1));     // frame define, index 1
        b.AddRange(Utf16Str("Frame.One"));
        b.AddRange(ShortBE(0));      // frame terminator
        b.Add(0x06);                 // EndBatch
        return b.ToArray();
    }

    [Test]
    public void Parse_v2_truncatedBeforeOnCpuByte_returnsWhatParsed()
    {
        var full = BuildV2Batch(onCpu: true);

        // Field reads within a sample DO bound-check against the logical `length`, not just the
        // physical array (see Parse_logical_length_shorter_than_buffer_stops_before_reading_stale_bytes),
        // so cutting `length` alone would already exercise the truncation path. This test instead
        // physically shortens the array to also prove no read reaches past the array itself.
        var prefix = new List<byte>();
        prefix.Add(0x01);                 // StartBatch
        prefix.Add(0x02);                 // version = 2
        prefix.AddRange(Int64BE(123L));   // timestamp
        prefix.Add(0x02);                 // StartSample
        prefix.AddRange(Utf16Str("t1"));  // thread name
        prefix.AddRange(Int64BE(4242L));  // osThreadId
        prefix.AddRange(Int64BE(0L));     // traceHigh
        prefix.AddRange(Int64BE(0L));     // traceLow
        prefix.AddRange(Int64BE(0L));     // spanId
        var cutLength = prefix.Count;     // ends right before the OnCpu byte

        var truncated = new byte[cutLength];
        Array.Copy(full, truncated, cutLength);

        var samples = BufferParser.Parse(truncated, truncated.Length);
        Assert.That(samples, Is.Empty);
    }

    // --- batch v3 IsAgentWork flag ---

    private static byte[] BuildV3Batch(bool onCpu, bool isAgentWork)
    {
        var b = new List<byte>();
        b.Add(0x01);                       // StartBatch
        b.Add(0x03);                       // version = 3
        b.AddRange(Int64BE(123L));         // timestamp
        b.Add(0x02);                       // StartSample
        b.AddRange(Utf16Str("t1"));        // thread name
        b.AddRange(Int64BE(4242L));        // osThreadId
        b.AddRange(Int64BE(0L));           // traceHigh
        b.AddRange(Int64BE(0L));           // traceLow
        b.AddRange(Int64BE(0L));           // spanId
        b.Add((byte)(onCpu ? 1 : 0));       // OnCpu (v2+)
        b.Add((byte)(isAgentWork ? 1 : 0)); // IsAgentWork (v3+)
        b.AddRange(ShortBE(-1));           // frame define, index 1
        b.AddRange(Utf16Str("Frame.One"));
        b.AddRange(ShortBE(0));            // frame terminator
        b.Add(0x06);                       // EndBatch
        return b.ToArray();
    }

    [Test]
    public void Parse_v3_capturesIsAgentWorkTrue()
    {
        var buf = BuildV3Batch(onCpu: false, isAgentWork: true);
        var samples = BufferParser.Parse(buf, buf.Length);
        Assert.That(samples, Has.Count.EqualTo(1));
        Assert.That(samples[0].IsAgentWork, Is.True);
    }

    [Test]
    public void Parse_v3_capturesIsAgentWorkFalse()
    {
        var buf = BuildV3Batch(onCpu: false, isAgentWork: false);
        var samples = BufferParser.Parse(buf, buf.Length);
        Assert.That(samples[0].IsAgentWork, Is.False);
    }

    [Test]
    public void Parse_v3_isAgentWorkUnaffectedByLegacyOnCpuByte()
    {
        var buf = BuildV3Batch(onCpu: true, isAgentWork: true);
        var samples = BufferParser.Parse(buf, buf.Length);
        Assert.Multiple(() =>
        {
            Assert.That(samples[0].IsAgentWork, Is.True);
            Assert.That(samples[0].Frames, Is.EqualTo(new[] { "Frame.One" }));
        });
    }

    [Test]
    public void Parse_v2_hasNoIsAgentWorkByte_defaultsFalse()
    {
        // v2 batch (built by the existing helper): legacy OnCpu byte present, no IsAgentWork byte after it.
        var buf = BuildV2Batch(onCpu: true);
        var samples = BufferParser.Parse(buf, buf.Length);
        Assert.That(samples[0].IsAgentWork, Is.False);
    }

    [Test]
    public void Parse_v2Through5Batch_SkipsLegacyOnCpuByteWithoutCorruptingIsAgentWork()
    {
        // Hand-build a v3 batch with the legacy onCpu byte set followed by isAgentWork=true.
        var buffer = BuildV3Batch(onCpu: true, isAgentWork: true);

        var samples = BufferParser.Parse(buffer, buffer.Length);

        // isAgentWork parsed correctly despite the now-discarded onCpu byte preceding it.
        Assert.That(samples, Has.Count.EqualTo(1));
        Assert.That(samples[0].IsAgentWork, Is.True);
    }

    // --- header bounds checking / batch version rejection / missing StartBatch ---

    [Test]
    public void Parse_startBatch_with_no_bytes_following_reports_parseFailed_and_no_samples()
    {
        // Only the opcode byte is present; the version + timestamp header never arrives.
        var buf = new byte[] { StartBatch };

        var samples = BufferParser.Parse(buf, buf.Length, out var stats, out var parseFailed);

        Assert.That(samples, Is.Empty);
        Assert.That(stats, Is.Null);
        Assert.That(parseFailed, Is.True);
    }

    [Test]
    public void Parse_startBatch_header_truncated_mid_timestamp_reports_parseFailed()
    {
        // Version byte present, timestamp cut short -- must not read a stale/leftover byte as version
        // for a subsequent field; it must be rejected outright.
        var buf = new byte[] { StartBatch, 0x01, 0x00, 0x00, 0x00 }; // 3 of the 8 timestamp bytes

        var samples = BufferParser.Parse(buf, buf.Length, out _, out var parseFailed);

        Assert.That(samples, Is.Empty);
        Assert.That(parseFailed, Is.True);
    }

    [Test]
    public void Parse_unknown_future_batchVersion_is_rejected_not_misparsed()
    {
        using var ms = new MemoryStream();
        ms.WriteByte(StartBatch); ms.WriteByte(99); WriteLong(ms, 1L); // version far beyond anything known
        ms.WriteByte(StartSample); WriteString(ms, "t1"); WriteLong(ms, 1); WriteLong(ms, 0); WriteLong(ms, 0); WriteLong(ms, 0);
        WriteShort(ms, 0);
        ms.WriteByte(EndBatch);
        var buf = ms.ToArray();

        var samples = BufferParser.Parse(buf, buf.Length, out _, out var parseFailed);

        Assert.That(samples, Is.Empty); // must not attempt to parse the sample under a version it doesn't know
        Assert.That(parseFailed, Is.True);
    }

    [Test]
    public void Parse_batchVersion_zero_is_rejected()
    {
        using var ms = new MemoryStream();
        ms.WriteByte(StartBatch); ms.WriteByte(0); WriteLong(ms, 1L);
        ms.WriteByte(EndBatch);
        var buf = ms.ToArray();

        var samples = BufferParser.Parse(buf, buf.Length, out _, out var parseFailed);

        Assert.That(samples, Is.Empty);
        Assert.That(parseFailed, Is.True);
    }

    [Test]
    public void Parse_startSample_without_a_preceding_startBatch_is_rejected()
    {
        using var ms = new MemoryStream();
        ms.WriteByte(StartSample); WriteString(ms, "t1"); WriteLong(ms, 1); WriteLong(ms, 0); WriteLong(ms, 0); WriteLong(ms, 0);
        WriteShort(ms, 0);
        ms.WriteByte(EndBatch);
        var buf = ms.ToArray();

        var samples = BufferParser.Parse(buf, buf.Length, out _, out var parseFailed);

        Assert.That(samples, Is.Empty);
        Assert.That(parseFailed, Is.True);
    }

    [Test]
    public void Parse_batchStats_without_a_preceding_startBatch_is_rejected()
    {
        using var ms = new MemoryStream();
        ms.WriteByte(BatchStats);
        WriteLong(ms, 1L);
        ms.Write(new byte[] { 0, 0, 0, 1 }, 0, 4);
        ms.Write(new byte[] { 0, 0, 0, 1 }, 0, 4);
        ms.Write(new byte[] { 0, 0, 0, 1 }, 0, 4);
        ms.WriteByte(EndBatch);
        var buf = ms.ToArray();

        var samples = BufferParser.Parse(buf, buf.Length, out var stats, out var parseFailed);

        Assert.That(samples, Is.Empty);
        Assert.That(stats, Is.Null);
        Assert.That(parseFailed, Is.True);
    }

    [Test]
    public void Parse_valid_batch_reports_parseFailed_false()
    {
        var buf = OneSampleBatch("worker", 1, 0, 0, 0, new[] { "F()" });

        var samples = BufferParser.Parse(buf, buf.Length, out _, out var parseFailed);

        Assert.That(samples, Has.Count.EqualTo(1));
        Assert.That(parseFailed, Is.False);
    }

    [Test]
    public void Parse_truncated_buffer_reports_parseFailed_true()
    {
        var buf = OneSampleBatch("worker", 1, 0, 0, 0, new[] { "F()" });

        var samples = BufferParser.Parse(buf, buf.Length - 3, out _, out var parseFailed);

        Assert.That(samples, Is.Empty);
        Assert.That(parseFailed, Is.True);
    }

    [Test]
    public void Parse_batch_with_no_endBatch_opcode_still_returns_completed_samples()
    {
        // The writer's own EndBatch byte is missing entirely (not truncated mid-record -- every
        // sample is fully intact, the buffer simply ends after it). The reader loop falls out
        // because `pos >= length`, not via the EndBatch case; must not be treated as a failure.
        using var ms = new MemoryStream();
        ms.WriteByte(StartBatch); ms.WriteByte(1); WriteLong(ms, 1L);
        ms.WriteByte(StartSample); WriteString(ms, "t1"); WriteLong(ms, 1); WriteLong(ms, 0); WriteLong(ms, 0); WriteLong(ms, 0);
        WriteShort(ms, 0); // no frames
        var buf = ms.ToArray(); // no EndBatch byte appended

        var samples = BufferParser.Parse(buf, buf.Length, out _, out var parseFailed);

        Assert.That(samples, Has.Count.EqualTo(1));
        Assert.That(parseFailed, Is.False);
    }

    [Test]
    public void Parse_batchStats_before_any_startSample_is_captured_with_no_samples()
    {
        // BatchStats only requires a preceding StartBatch, not a StartSample -- a sweep that captured
        // stats but walked zero threads must still report them, with an empty (not rejected) sample list.
        using var ms = new MemoryStream();
        ms.WriteByte(StartBatch); ms.WriteByte(1); WriteLong(ms, 1L);
        ms.WriteByte(BatchStats);
        WriteLong(ms, 7L); // microsSuspended
        ms.Write(new byte[] { 0, 0, 0, 0 }, 0, 4); // threads
        ms.Write(new byte[] { 0, 0, 0, 0 }, 0, 4); // frames
        ms.Write(new byte[] { 0, 0, 0, 4 }, 0, 4); // skipped
        ms.WriteByte(EndBatch);
        var buf = ms.ToArray();

        var samples = BufferParser.Parse(buf, buf.Length, out var stats, out var parseFailed);

        Assert.That(samples, Is.Empty);
        Assert.That(parseFailed, Is.False);
        Assert.That(stats, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(stats!.MicrosSuspended, Is.EqualTo(7L));
            Assert.That(stats.Skipped, Is.EqualTo(4));
        });
    }

    [Test]
    public void Parse_v3_truncatedBeforeIsAgentWorkByte_returnsWhatParsed()
    {
        var full = BuildV3Batch(onCpu: true, isAgentWork: true);

        // Same technique as the v2 truncation test: physically shorten the array right after the
        // OnCpu byte (before the IsAgentWork byte) by rebuilding the prefix independently.
        var prefix = new List<byte>();
        prefix.Add(0x01);
        prefix.Add(0x03);
        prefix.AddRange(Int64BE(123L));
        prefix.Add(0x02);
        prefix.AddRange(Utf16Str("t1"));
        prefix.AddRange(Int64BE(4242L));
        prefix.AddRange(Int64BE(0L));
        prefix.AddRange(Int64BE(0L));
        prefix.AddRange(Int64BE(0L));
        prefix.Add(1); // OnCpu byte
        var cutLength = prefix.Count; // ends right before the IsAgentWork byte

        var truncated = new byte[cutLength];
        Array.Copy(full, truncated, cutLength);

        var samples = BufferParser.Parse(truncated, truncated.Length);
        Assert.That(samples, Is.Empty);
    }

    // --- batch v4 BatchStats: deferredThreads + actualSamplePeriodMs (Cluster H, fixes 2 & 3) ---

    [Test]
    public void Parse_v4_batchStats_captures_deferred_threads_and_actual_sample_period()
    {
        using var ms = new MemoryStream();
        ms.WriteByte(StartBatch); ms.WriteByte(4); WriteLong(ms, 1L); // version 4
        ms.WriteByte(BatchStats);
        WriteLong(ms, 42L);                          // microsSuspended
        ms.Write(new byte[] { 0, 0, 0, 10 }, 0, 4);  // threads (emitted)
        ms.Write(new byte[] { 0, 0, 0, 20 }, 0, 4);  // frames
        ms.Write(new byte[] { 0, 0, 0, 3 }, 0, 4);   // skipped
        ms.Write(new byte[] { 0, 0, 1, 0 }, 0, 4);   // deferredThreads == 256 (v4)
        ms.Write(new byte[] { 0, 0, 0, 200 }, 0, 4); // actualSamplePeriodMs == 200 (v4)
        ms.WriteByte(EndBatch);
        var buf = ms.ToArray();

        var samples = BufferParser.Parse(buf, buf.Length, out var stats, out var parseFailed);

        Assert.That(parseFailed, Is.False);
        Assert.That(stats, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(stats!.MicrosSuspended, Is.EqualTo(42L));
            Assert.That(stats.Threads, Is.EqualTo(10));
            Assert.That(stats.Frames, Is.EqualTo(20));
            Assert.That(stats.Skipped, Is.EqualTo(3));
            Assert.That(stats.DeferredThreads, Is.EqualTo(256));
            Assert.That(stats.ActualSamplePeriodMs, Is.EqualTo(200));
        });
    }

    [Test]
    public void Parse_v3_batchStats_defaults_the_new_v4_fields_to_zero()
    {
        // A v3 BatchStats record carries only the four legacy int32s; the parser must not read past them,
        // and the two v4 fields default to 0 -- byte-for-byte the same layout both sides shipped before v4.
        using var ms = new MemoryStream();
        ms.WriteByte(StartBatch); ms.WriteByte(3); WriteLong(ms, 1L);
        ms.WriteByte(BatchStats);
        WriteLong(ms, 7L);
        ms.Write(new byte[] { 0, 0, 0, 1 }, 0, 4);
        ms.Write(new byte[] { 0, 0, 0, 2 }, 0, 4);
        ms.Write(new byte[] { 0, 0, 0, 3 }, 0, 4);
        ms.WriteByte(EndBatch);
        var buf = ms.ToArray();

        var samples = BufferParser.Parse(buf, buf.Length, out var stats, out var parseFailed);

        Assert.That(parseFailed, Is.False);
        Assert.That(stats, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(stats!.Skipped, Is.EqualTo(3));
            Assert.That(stats.DeferredThreads, Is.EqualTo(0));
            Assert.That(stats.ActualSamplePeriodMs, Is.EqualTo(0));
        });
    }

    [Test]
    public void Parse_v4_batchStats_truncated_before_the_new_fields_reports_parseFailed()
    {
        // A v4 batch that ends after `skipped` (the two v4 int32s never arrive) must be rejected outright,
        // not silently accepted with stale/garbage deferred/period values.
        using var ms = new MemoryStream();
        ms.WriteByte(StartBatch); ms.WriteByte(4); WriteLong(ms, 1L);
        ms.WriteByte(BatchStats);
        WriteLong(ms, 7L);
        ms.Write(new byte[] { 0, 0, 0, 1 }, 0, 4); // threads
        ms.Write(new byte[] { 0, 0, 0, 2 }, 0, 4); // frames
        ms.Write(new byte[] { 0, 0, 0, 3 }, 0, 4); // skipped -- deferred + period missing
        var buf = ms.ToArray();

        var samples = BufferParser.Parse(buf, buf.Length, out var stats, out var parseFailed);

        Assert.That(samples, Is.Empty);
        Assert.That(stats, Is.Null, "the truncated stats record must not be published half-read");
        Assert.That(parseFailed, Is.True);
    }

    [Test]
    public void Parse_v4_sample_layout_still_reads_isAgentWork_past_legacy_onCpu_byte()
    {
        // v4 changes only the BatchStats trailer; the per-sample layout (legacy OnCpu byte, then
        // IsAgentWork v3) is unchanged, so a v4 sample must still decode IsAgentWork correctly.
        using var ms = new MemoryStream();
        ms.WriteByte(StartBatch); ms.WriteByte(4); WriteLong(ms, 1L);
        ms.WriteByte(StartSample); WriteString(ms, "t1"); WriteLong(ms, 1); WriteLong(ms, 0); WriteLong(ms, 0); WriteLong(ms, 0);
        ms.WriteByte(1); // legacy OnCpu byte (discarded)
        ms.WriteByte(1); // IsAgentWork
        WriteShort(ms, -1); WriteString(ms, "Frame.One"); WriteShort(ms, 0);
        ms.WriteByte(EndBatch);
        var buf = ms.ToArray();

        var samples = BufferParser.Parse(buf, buf.Length);

        Assert.That(samples, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(samples[0].IsAgentWork, Is.True);
            Assert.That(samples[0].Frames, Is.EqualTo(new[] { "Frame.One" }));
        });
    }

    // --- batch v5 BatchStats: truncatedThreads + droppedTicks (Cluster 1, native data-loss counters) ---

    [Test]
    public void Parse_v5_batchStats_captures_truncated_threads_and_dropped_ticks()
    {
        using var ms = new MemoryStream();
        ms.WriteByte(StartBatch); ms.WriteByte(5); WriteLong(ms, 1L); // version 5
        ms.WriteByte(BatchStats);
        WriteLong(ms, 42L);                          // microsSuspended
        ms.Write(new byte[] { 0, 0, 0, 10 }, 0, 4);  // threads (emitted)
        ms.Write(new byte[] { 0, 0, 0, 20 }, 0, 4);  // frames
        ms.Write(new byte[] { 0, 0, 0, 3 }, 0, 4);   // skipped
        ms.Write(new byte[] { 0, 0, 1, 0 }, 0, 4);   // deferredThreads == 256 (v4)
        ms.Write(new byte[] { 0, 0, 0, 200 }, 0, 4); // actualSamplePeriodMs == 200 (v4)
        ms.Write(new byte[] { 0, 0, 0, 7 }, 0, 4);   // truncatedThreads == 7 (v5)
        ms.Write(new byte[] { 0, 0, 0, 9 }, 0, 4);   // droppedTicks == 9 (v5)
        ms.WriteByte(EndBatch);
        var buf = ms.ToArray();

        var samples = BufferParser.Parse(buf, buf.Length, out var stats, out var parseFailed);

        Assert.That(parseFailed, Is.False);
        Assert.That(stats, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(stats!.DeferredThreads, Is.EqualTo(256));
            Assert.That(stats.ActualSamplePeriodMs, Is.EqualTo(200));
            Assert.That(stats.TruncatedThreads, Is.EqualTo(7));
            Assert.That(stats.DroppedTicks, Is.EqualTo(9));
        });
    }

    [Test]
    public void Parse_v4_batchStats_defaults_the_new_v5_fields_to_zero()
    {
        // A v4 BatchStats record carries only the six int32s through actualSamplePeriodMs; the parser must
        // not read past them, and the two v5 fields default to 0 -- byte-for-byte the layout both sides
        // shipped before v5.
        using var ms = new MemoryStream();
        ms.WriteByte(StartBatch); ms.WriteByte(4); WriteLong(ms, 1L);
        ms.WriteByte(BatchStats);
        WriteLong(ms, 7L);
        ms.Write(new byte[] { 0, 0, 0, 1 }, 0, 4);   // threads
        ms.Write(new byte[] { 0, 0, 0, 2 }, 0, 4);   // frames
        ms.Write(new byte[] { 0, 0, 0, 3 }, 0, 4);   // skipped
        ms.Write(new byte[] { 0, 0, 0, 4 }, 0, 4);   // deferredThreads
        ms.Write(new byte[] { 0, 0, 0, 5 }, 0, 4);   // actualSamplePeriodMs
        ms.WriteByte(EndBatch);
        var buf = ms.ToArray();

        var samples = BufferParser.Parse(buf, buf.Length, out var stats, out var parseFailed);

        Assert.That(parseFailed, Is.False);
        Assert.That(stats, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(stats!.ActualSamplePeriodMs, Is.EqualTo(5));
            Assert.That(stats.TruncatedThreads, Is.EqualTo(0));
            Assert.That(stats.DroppedTicks, Is.EqualTo(0));
        });
    }

    [Test]
    public void Parse_v5_batchStats_truncated_before_the_new_fields_reports_parseFailed()
    {
        // A v5 batch that ends after actualSamplePeriodMs (the two v5 int32s never arrive) must be rejected
        // outright, not silently accepted with stale/garbage truncated/dropped values.
        using var ms = new MemoryStream();
        ms.WriteByte(StartBatch); ms.WriteByte(5); WriteLong(ms, 1L);
        ms.WriteByte(BatchStats);
        WriteLong(ms, 7L);
        ms.Write(new byte[] { 0, 0, 0, 1 }, 0, 4); // threads
        ms.Write(new byte[] { 0, 0, 0, 2 }, 0, 4); // frames
        ms.Write(new byte[] { 0, 0, 0, 3 }, 0, 4); // skipped
        ms.Write(new byte[] { 0, 0, 0, 4 }, 0, 4); // deferredThreads
        ms.Write(new byte[] { 0, 0, 0, 5 }, 0, 4); // actualSamplePeriodMs -- v5 fields missing
        var buf = ms.ToArray();

        var samples = BufferParser.Parse(buf, buf.Length, out var stats, out var parseFailed);

        Assert.That(samples, Is.Empty);
        Assert.That(stats, Is.Null, "the truncated stats record must not be published half-read");
        Assert.That(parseFailed, Is.True);
    }

    // --- batch v6: legacy OnCpu byte removed (cpu/off_cpu buckets merged back into one) ---

    private static byte[] BuildV6Batch(bool isAgentWork)
    {
        var b = new List<byte>();
        b.Add(0x01);                       // StartBatch
        b.Add(0x06);                       // version = 6
        b.AddRange(Int64BE(123L));         // timestamp
        b.Add(0x02);                       // StartSample
        b.AddRange(Utf16Str("t1"));        // thread name
        b.AddRange(Int64BE(4242L));        // osThreadId
        b.AddRange(Int64BE(0L));           // traceHigh
        b.AddRange(Int64BE(0L));           // traceLow
        b.AddRange(Int64BE(0L));           // spanId
        b.Add((byte)(isAgentWork ? 1 : 0)); // IsAgentWork (v3+) -- directly after spanId, no OnCpu byte
        b.AddRange(ShortBE(-1));           // frame define, index 1
        b.AddRange(Utf16Str("Frame.One"));
        b.AddRange(ShortBE(0));            // frame terminator
        b.Add(0x06);                       // EndBatch
        return b.ToArray();
    }

    [Test]
    public void Parse_v6_hasNoOnCpuByte_readsIsAgentWorkDirectlyAfterSpanId()
    {
        var buf = BuildV6Batch(isAgentWork: true);

        var samples = BufferParser.Parse(buf, buf.Length);

        Assert.That(samples, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(samples[0].IsAgentWork, Is.True);
            Assert.That(samples[0].Frames, Is.EqualTo(new[] { "Frame.One" }));
        });
    }

    [Test]
    public void Parse_v6_capturesIsAgentWorkFalse()
    {
        var buf = BuildV6Batch(isAgentWork: false);

        var samples = BufferParser.Parse(buf, buf.Length);

        Assert.That(samples[0].IsAgentWork, Is.False);
    }

    // --- batch v7: per-sample cpuDeltaNanos (int64, -1 = unknown) directly after isAgentWork ---

    private static byte[] BuildBatchWithVersion(byte version, bool isAgentWork, long? cpuDeltaNanos)
    {
        var b = new List<byte>();
        b.Add(0x01);                        // StartBatch
        b.Add(version);                     // version
        b.AddRange(Int64BE(123L));          // timestamp
        b.Add(0x02);                        // StartSample
        b.AddRange(Utf16Str("t1"));         // thread name
        b.AddRange(Int64BE(4242L));         // osThreadId
        b.AddRange(Int64BE(0L));            // traceHigh
        b.AddRange(Int64BE(0L));            // traceLow
        b.AddRange(Int64BE(0L));            // spanId
        b.Add((byte)(isAgentWork ? 1 : 0)); // IsAgentWork
        if (cpuDeltaNanos.HasValue)
            b.AddRange(Int64BE(cpuDeltaNanos.Value)); // cpuDeltaNanos (v7+)
        b.AddRange(ShortBE(-1));            // frame define, index 1
        b.AddRange(Utf16Str("Frame.One"));
        b.AddRange(ShortBE(0));             // frame terminator
        b.Add(0x06);                        // EndBatch
        return b.ToArray();
    }

    [Test]
    public void Parse_v7_reads_cpu_delta_nanos()
    {
        var buf = BuildBatchWithVersion(7, isAgentWork: true, cpuDeltaNanos: 2_500_000L);

        var samples = BufferParser.Parse(buf, buf.Length, out _, out var parseFailed);

        Assert.That(parseFailed, Is.False);
        Assert.That(samples, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(samples[0].Cpu.CpuDeltaNanos, Is.EqualTo(2_500_000L));
            Assert.That(samples[0].IsAgentWork, Is.True);
            Assert.That(samples[0].Frames, Is.EqualTo(new[] { "Frame.One" }));
        });
    }

    [Test]
    public void Parse_v7_reads_the_unknown_cpu_delta_nanos_sentinel()
    {
        var buf = BuildBatchWithVersion(7, isAgentWork: false, cpuDeltaNanos: -1L);

        var samples = BufferParser.Parse(buf, buf.Length);

        Assert.That(samples[0].Cpu.CpuDeltaNanos, Is.EqualTo(-1L));
    }

    [Test]
    public void Parse_v6_cpu_delta_nanos_is_minus_one()
    {
        var buf = BuildV6Batch(isAgentWork: true);

        var samples = BufferParser.Parse(buf, buf.Length, out _, out var parseFailed);

        Assert.That(parseFailed, Is.False);
        Assert.That(samples[0].Cpu.CpuDeltaNanos, Is.EqualTo(-1L));
    }

    [Test]
    public void Parse_v7_truncated_before_cpu_delta_nanos_reports_parse_failed()
    {
        var buf = BuildBatchWithVersion(7, isAgentWork: true, cpuDeltaNanos: 1L);
        // cut inside the cpuDeltaNanos field: header(10) + StartSample(1) + name(2+4) + 4 longs(32) + isAgentWork(1) + 3 bytes
        var truncatedLength = 10 + 1 + 6 + 32 + 1 + 3;

        BufferParser.Parse(buf, truncatedLength, out _, out var parseFailed);

        Assert.That(parseFailed, Is.True);
    }

    // --- batch v8: per-sample runState (uint8) + threadStamp (int64) after cpuDeltaNanos; BatchStats gains idleSkippedThreads ---

    private static byte[] BuildV8Batch(long cpuDeltaNanos, byte runState, long threadStamp, byte version = 8)
    {
        var b = new List<byte>();
        b.Add(0x01);                        // StartBatch
        b.Add(version);                     // version
        b.AddRange(Int64BE(123L));          // timestamp
        b.Add(0x02);                        // StartSample
        b.AddRange(Utf16Str("t1"));         // thread name
        b.AddRange(Int64BE(4242L));         // osThreadId
        b.AddRange(Int64BE(0L));            // traceHigh
        b.AddRange(Int64BE(0L));            // traceLow
        b.AddRange(Int64BE(0L));            // spanId
        b.Add(1);                           // IsAgentWork
        b.AddRange(Int64BE(cpuDeltaNanos)); // cpuDeltaNanos
        b.Add(runState);                    // runState (v8+)
        b.AddRange(Int64BE(threadStamp));   // threadStamp (v8+)
        b.AddRange(ShortBE(-1));            // frame define, index 1
        b.AddRange(Utf16Str("Frame.One"));
        b.AddRange(ShortBE(0));             // frame terminator
        b.Add(0x06);                        // EndBatch
        return b.ToArray();
    }

    [TestCase((byte)0, ThreadRunState.Unknown)]
    [TestCase((byte)1, ThreadRunState.Running)]
    [TestCase((byte)2, ThreadRunState.Waiting)]
    public void Parse_v8_reads_run_state_and_stamp(byte wireRunState, ThreadRunState expected)
    {
        var buf = BuildV8Batch(cpuDeltaNanos: 7_000L, runState: wireRunState, threadStamp: 0x0102030405060708L);

        var samples = BufferParser.Parse(buf, buf.Length, out _, out var parseFailed);

        Assert.That(parseFailed, Is.False);
        Assert.That(samples, Has.Count.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(samples[0].Cpu.CpuDeltaNanos, Is.EqualTo(7_000L));
            Assert.That(samples[0].Cpu.RunState, Is.EqualTo(expected));
            Assert.That(samples[0].Cpu.ThreadStamp, Is.EqualTo(0x0102030405060708L));
            Assert.That(samples[0].IsAgentWork, Is.True);
            Assert.That(samples[0].Frames, Is.EqualTo(new[] { "Frame.One" }));
        });
    }

    [Test]
    public void Parse_v8_unrecognized_run_state_byte_maps_to_unknown()
    {
        var buf = BuildV8Batch(cpuDeltaNanos: 1L, runState: 9, threadStamp: 1L);

        var samples = BufferParser.Parse(buf, buf.Length, out _, out var parseFailed);

        Assert.That(parseFailed, Is.False);
        Assert.That(samples[0].Cpu.RunState, Is.EqualTo(ThreadRunState.Unknown));
    }

    [Test]
    public void Parse_v7_run_state_is_unknown_and_stamp_is_zero()
    {
        var buf = BuildBatchWithVersion(7, isAgentWork: true, cpuDeltaNanos: 5L);

        var samples = BufferParser.Parse(buf, buf.Length, out _, out var parseFailed);

        Assert.That(parseFailed, Is.False);
        Assert.Multiple(() =>
        {
            Assert.That(samples[0].Cpu.RunState, Is.EqualTo(ThreadRunState.Unknown));
            Assert.That(samples[0].Cpu.ThreadStamp, Is.EqualTo(0L));
        });
    }

    [Test]
    public void Parse_v8_truncated_inside_run_state_and_stamp_reports_parse_failed()
    {
        var buf = BuildV8Batch(cpuDeltaNanos: 1L, runState: 1, threadStamp: 1L);
        // header(10) + StartSample(1) + name(2+4) + 4 longs(32) + isAgentWork(1) + cpuDelta(8) + runState(1) + 3 stamp bytes
        var truncatedLength = 10 + 1 + 6 + 32 + 1 + 8 + 1 + 3;

        BufferParser.Parse(buf, truncatedLength, out _, out var parseFailed);

        Assert.That(parseFailed, Is.True);
    }

    private static byte[] BuildBatchStatsOnly(byte version, bool includeIdleSkipped)
    {
        using var ms = new MemoryStream();
        ms.WriteByte(StartBatch); ms.WriteByte(version); WriteLong(ms, 1L);
        ms.WriteByte(BatchStats);
        WriteLong(ms, 7L);
        ms.Write(new byte[] { 0, 0, 0, 1 }, 0, 4); // threads
        ms.Write(new byte[] { 0, 0, 0, 2 }, 0, 4); // frames
        ms.Write(new byte[] { 0, 0, 0, 3 }, 0, 4); // skipped
        ms.Write(new byte[] { 0, 0, 0, 4 }, 0, 4); // deferredThreads
        ms.Write(new byte[] { 0, 0, 0, 5 }, 0, 4); // actualSamplePeriodMs
        ms.Write(new byte[] { 0, 0, 0, 6 }, 0, 4); // truncatedThreads
        ms.Write(new byte[] { 0, 0, 0, 7 }, 0, 4); // droppedTicks
        if (includeIdleSkipped)
            ms.Write(new byte[] { 0, 0, 0, 8 }, 0, 4); // idleSkippedThreads (v8+)
        ms.WriteByte(EndBatch);
        return ms.ToArray();
    }

    [Test]
    public void Parse_v8_batch_stats_captures_idle_skipped()
    {
        var buf = BuildBatchStatsOnly(8, includeIdleSkipped: true);

        BufferParser.Parse(buf, buf.Length, out var stats, out var parseFailed);

        Assert.That(parseFailed, Is.False);
        Assert.Multiple(() =>
        {
            Assert.That(stats.DroppedTicks, Is.EqualTo(7));
            Assert.That(stats.IdleSkippedThreads, Is.EqualTo(8));
        });
    }

    [Test]
    public void Parse_v7_batch_stats_idle_skipped_is_zero()
    {
        var buf = BuildBatchStatsOnly(7, includeIdleSkipped: false);

        BufferParser.Parse(buf, buf.Length, out var stats, out var parseFailed);

        Assert.That(parseFailed, Is.False);
        Assert.Multiple(() =>
        {
            Assert.That(stats.DroppedTicks, Is.EqualTo(7));
            Assert.That(stats.IdleSkippedThreads, Is.EqualTo(0));
        });
    }

    [Test]
    public void Parse_v8_batch_stats_truncated_before_idle_skipped_reports_parse_failed()
    {
        var buf = BuildBatchStatsOnly(8, includeIdleSkipped: false);

        BufferParser.Parse(buf, buf.Length, out var stats, out var parseFailed);

        Assert.That(parseFailed, Is.True);
        Assert.That(stats, Is.Null);
    }

    [Test]
    public void Parse_v9_is_rejected()
    {
        var buf = BuildV8Batch(cpuDeltaNanos: 1L, runState: 1, threadStamp: 1L, version: 9);

        var samples = BufferParser.Parse(buf, buf.Length, out _, out var parseFailed);

        Assert.That(parseFailed, Is.True);
        Assert.That(samples, Is.Empty);
    }

    [Test]
    public void Parse_reports_the_batch_version_via_the_out_parameter()
    {
        var buf = BuildV8Batch(cpuDeltaNanos: 1L, runState: 1, threadStamp: 1L, version: 8);

        BufferParser.Parse(buf, buf.Length, out _, out var parseFailed, out var batchVersion);

        Assert.Multiple(() =>
        {
            Assert.That(parseFailed, Is.False);
            Assert.That(batchVersion, Is.EqualTo(8));
        });
    }

    [Test]
    public void Parse_reports_an_older_batch_version_via_the_out_parameter()
    {
        var buf = BuildBatchWithVersion(6, isAgentWork: true, cpuDeltaNanos: null);

        BufferParser.Parse(buf, buf.Length, out _, out var parseFailed, out var batchVersion);

        Assert.Multiple(() =>
        {
            Assert.That(parseFailed, Is.False);
            Assert.That(batchVersion, Is.EqualTo(6));
        });
    }

    [Test]
    public void Parse_an_empty_buffer_reports_batch_version_zero()
    {
        BufferParser.Parse(Array.Empty<byte>(), 0, out _, out var parseFailed, out var batchVersion);

        Assert.Multiple(() =>
        {
            Assert.That(parseFailed, Is.False);
            Assert.That(batchVersion, Is.EqualTo(0));
        });
    }

    [Test]
    public void Parse_a_rejected_future_version_reports_batch_version_zero()
    {
        var buf = BuildV8Batch(cpuDeltaNanos: 1L, runState: 1, threadStamp: 1L, version: 9);

        BufferParser.Parse(buf, buf.Length, out _, out var parseFailed, out var batchVersion);

        Assert.Multiple(() =>
        {
            Assert.That(parseFailed, Is.True);
            Assert.That(batchVersion, Is.EqualTo(0), "the rejected version is never written as a valid batch version");
        });
    }

    [Test]
    public void MinBatchVersionWithCpuDeltas_has_the_documented_value()
    {
        Assert.That(BufferParser.MinBatchVersionWithCpuDeltas, Is.EqualTo(7));
    }
}

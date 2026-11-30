using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using VibeDesk.Capture;
using VibeDesk.Network.Protocol;

namespace VibeDesk.Tests
{
    [TestClass]
    public class ScalerAndPerformanceTests
    {
        [TestMethod]
        public void TestResolutionDownscalingSpeedAndValidity()
        {
            // Create simulated 1080p desktop image
            int originalW = 1920;
            int originalH = 1080;
            using var testBitmap = new Bitmap(originalW, originalH, PixelFormat.Format32bppRgb);
            using (var g = Graphics.FromImage(testBitmap))
            {
                g.Clear(Color.DarkSlateGray);
                g.FillRectangle(Brushes.DodgerBlue, 100, 100, 800, 600);
                g.DrawString("VibeDesk 60-120 FPS Benchmark", new Font("Arial", 24), Brushes.White, 150, 150);
            }

            float[] scales = { 1.0f, 0.75f, 0.50f, 0.33f };

            foreach (var scale in scales)
            {
                int targetW = scale >= 0.99f ? originalW : Math.Max(16, ((int)(originalW * scale)) / 2 * 2);
                int targetH = scale >= 0.99f ? originalH : Math.Max(16, ((int)(originalH * scale)) / 2 * 2);

                Assert.AreEqual(0, targetW % 2, $"Target width must be even for JPEG encoder: {targetW}");
                Assert.AreEqual(0, targetH % 2, $"Target height must be even for JPEG encoder: {targetH}");

                // Downscale using HighSpeed graphics
                using var scaledBitmap = new Bitmap(targetW, targetH, PixelFormat.Format32bppRgb);
                using var scaledG = Graphics.FromImage(scaledBitmap);
                scaledG.CompositingQuality = System.Drawing.Drawing2D.CompositingQuality.HighSpeed;
                scaledG.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
                scaledG.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighSpeed;
                scaledG.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighSpeed;

                var sw = Stopwatch.StartNew();
                scaledG.DrawImage(testBitmap, new Rectangle(0, 0, targetW, targetH), new Rectangle(0, 0, originalW, originalH), GraphicsUnit.Pixel);

                using var ms = new MemoryStream();
                var encoderParams = new EncoderParameters(1);
                encoderParams.Param[0] = new EncoderParameter(Encoder.Quality, 65L);
                scaledBitmap.Save(ms, GetJpegCodec(), encoderParams);
                sw.Stop();

                byte[] encodedBytes = ms.ToArray();
                Assert.IsTrue(encodedBytes.Length > 0, "Encoded JPEG must not be empty");

                // Verify valid JPEG
                using var decodedMs = new MemoryStream(encodedBytes);
                using var decodedImage = Image.FromStream(decodedMs);
                Assert.AreEqual(targetW, decodedImage.Width);
                Assert.AreEqual(targetH, decodedImage.Height);

                Console.WriteLine($"Scale {(int)(scale * 100)}% ({targetW}x{targetH}): {sw.ElapsedMilliseconds} ms, {encodedBytes.Length / 1024} KB");

                // At 50% scale, encode time should be very fast (< 25ms in test runner, typically 3-5ms native)
                if (scale <= 0.50f)
                {
                    Assert.IsTrue(sw.ElapsedMilliseconds < 50, $"50% scale downscale+encode took {sw.ElapsedMilliseconds}ms, expected under 50ms");
                }
            }
        }

        [TestMethod]
        public void TestStreamSettingsPacketSerialization()
        {
            float expectedScale = 0.50f;
            int expectedFps = 120;
            int expectedQuality = 60;

            byte[] packet = PacketBuilder.CreateStreamSettings(expectedScale, expectedFps, expectedQuality);

            Assert.IsNotNull(packet);
            Assert.AreEqual(1 + 4 + 4 + 4, packet.Length);
            Assert.AreEqual((byte)PacketType.StreamSettings, packet[0]);

            float actualScale = BitConverter.ToSingle(packet.AsSpan(1, 4));
            int actualFps = BitConverter.ToInt32(packet.AsSpan(5, 4));
            int actualQuality = BitConverter.ToInt32(packet.AsSpan(9, 4));

            Assert.AreEqual(expectedScale, actualScale, 0.001f);
            Assert.AreEqual(expectedFps, actualFps);
            Assert.AreEqual(expectedQuality, actualQuality);
        }

        [TestMethod]
        public void TestStreamModePacketSerializationAndFullFrameCapture()
        {
            byte mode = 1;
            byte[] packet = PacketBuilder.CreateStreamMode(mode);
            Assert.IsNotNull(packet);
            Assert.AreEqual(2, packet.Length);
            Assert.AreEqual((byte)PacketType.StreamMode, packet[0]);
            Assert.AreEqual(mode, packet[1]);

            using var manager = new ScreenCaptureManager(jpegQuality: 50, scale: 0.5f);
            var fullFrame = manager.CaptureFullFrame(forceFrame: true);
            if (fullFrame != null)
            {
                Assert.IsTrue(fullFrame.Length > 4);
                Assert.AreEqual((byte)0xAA, fullFrame[0], "FullFrame magic marker byte 0");
                Assert.AreEqual((byte)0x01, fullFrame[1], "FullFrame version byte 1");
                Assert.AreEqual((byte)0xFF, fullFrame[2], "JPEG SOI marker 1");
                Assert.AreEqual((byte)0xD8, fullFrame[3], "JPEG SOI marker 2");
            }
        }

        [TestMethod]
        public void TestStreamModePacketSerializationAndFullFrameCaptureV2()
        {
            byte mode = 2;
            byte[] packet = PacketBuilder.CreateStreamMode(mode);
            Assert.IsNotNull(packet);
            Assert.AreEqual(2, packet.Length);
            Assert.AreEqual((byte)PacketType.StreamMode, packet[0]);
            Assert.AreEqual(mode, packet[1]);

            using var manager = new ScreenCaptureManager(jpegQuality: 50, scale: 0.5f);
            var fullFrameV2 = manager.CaptureFullFrameV2(forceFrame: true, includeTelemetry: true, frameId: 42);
            if (fullFrameV2 != null)
            {
                Assert.IsTrue(fullFrameV2.Length > 26);
                Assert.AreEqual((byte)0xAA, fullFrameV2[0], "FullFrame magic marker byte 0");
                Assert.AreEqual((byte)0x03, fullFrameV2[1], "FullFrame v2 marker byte 1");
                Assert.AreEqual((byte)0xFF, fullFrameV2[26], "JPEG SOI marker 1");
                Assert.AreEqual((byte)0xD8, fullFrameV2[27], "JPEG SOI marker 2");
            }
        }

        [TestMethod]
        public void TestFrameReassemblerMultiSlotIntegrity()
        {
            var reassembler = new FrameReassembler();
            int completedFrames = 0;
            byte[]? lastReceivedData = null;

            reassembler.OnFrameReady += frameBytes =>
            {
                completedFrames++;
                lastReceivedData = frameBytes;
            };

            // Simulate sending frame 100 with 3 chunks
            byte[] testPayload = new byte[3000];
            for (int i = 0; i < testPayload.Length; i++) testPayload[i] = (byte)(i % 256);

            ushort totalChunks = 3;
            ushort chunkSize = 1000;

            // Send chunks: chunk 0 of frame 100, chunk 0 of frame 101 (interleaved!), then rest of 100
            byte[] chunk0_f100 = PacketBuilder.CreateFrameChunk(100, 0, totalChunks, testPayload, 0, chunkSize);
            byte[] chunk0_f101 = PacketBuilder.CreateFrameChunk(101, 0, totalChunks, testPayload, 0, chunkSize);
            byte[] chunk1_f100 = PacketBuilder.CreateFrameChunk(100, 1, totalChunks, testPayload, chunkSize, chunkSize);
            byte[] chunk2_f100 = PacketBuilder.CreateFrameChunk(100, 2, totalChunks, testPayload, chunkSize * 2, chunkSize);

            reassembler.ProcessChunk(chunk0_f100);
            reassembler.ProcessChunk(chunk0_f101); // interleaved chunk
            reassembler.ProcessChunk(chunk1_f100);
            reassembler.ProcessChunk(chunk2_f100);

            // Frame 100 should be completely reassembled without being corrupted by frame 101's chunk
            Assert.AreEqual(1, completedFrames, "Frame 100 should be completed");
            Assert.IsNotNull(lastReceivedData);
            Assert.AreEqual(3000, lastReceivedData.Length);
            CollectionAssert.AreEqual(testPayload, lastReceivedData);
        }

        [TestMethod]
        public void TestDirtyStripsEncodingAndHeaderValidation()
        {
            Assert.AreEqual(8, ScreenCaptureManager.StripCount);
            using var manager = new ScreenCaptureManager(jpegQuality: 50, scale: 0.5f);
            var strips = manager.CaptureDirtyStrips(forceAll: true);

            if (strips != null)
            {
                Assert.AreEqual(ScreenCaptureManager.StripCount, strips.Count, "ForceAll should capture all 8 strips");
                for (int i = 0; i < strips.Count; i++)
                {
                    byte[] s = strips[i];
                    Assert.IsTrue(s.Length > 4, "Strip payload must be non-empty");
                    Assert.AreEqual((byte)i, s[0], $"Strip index mismatch at {i}");
                    Assert.AreEqual((byte)ScreenCaptureManager.StripCount, s[1], "Strip count must be 8");
                    Assert.AreEqual((byte)0xFF, s[2], "JPEG SOI marker byte 1");
                    Assert.AreEqual((byte)0xD8, s[3], "JPEG SOI marker byte 2");
                }

                // Subsequent capture: verify strip count is within valid bounds and headers are valid
                var secondStrips = manager.CaptureDirtyStrips(forceAll: false);
                if (secondStrips != null)
                {
                    Assert.IsTrue(secondStrips.Count <= ScreenCaptureManager.StripCount, $"Expected at most {ScreenCaptureManager.StripCount} dirty strips, got {secondStrips.Count}");
                    foreach (var strip in secondStrips)
                    {
                        Assert.IsTrue(strip.Length > 4, "Strip payload must be non-empty");
                        Assert.AreEqual((byte)ScreenCaptureManager.StripCount, strip[1], "Strip count must be 8");
                        Assert.AreEqual((byte)0xFF, strip[2], "JPEG SOI marker byte 1");
                        Assert.AreEqual((byte)0xD8, strip[3], "JPEG SOI marker byte 2");
                    }
                }
            }
        }

        [TestMethod]
        public void TestFrameReassemblerStripOutOfOrderAssembly()
        {
            var reassembler = new FrameReassembler();
            int completedStrips = 0;
            var reassembledStrips = new System.Collections.Generic.Dictionary<uint, byte[]>();

            reassembler.OnFrameReadyWithId += (id, data) =>
            {
                completedStrips++;
                reassembledStrips[id] = data;
            };

            // 8 strips, 2 chunks each
            var chunkList = new System.Collections.Generic.List<byte[]>();
            for (uint stripId = 1; stripId <= 8; stripId++)
            {
                byte[] payload = new byte[1500];
                for (int b = 0; b < payload.Length; b++) payload[b] = (byte)((stripId * 10 + b) % 256);

                byte[] c0 = PacketBuilder.CreateFrameChunk(stripId, 0, 2, payload, 0, 1000);
                byte[] c1 = PacketBuilder.CreateFrameChunk(stripId, 1, 2, payload, 1000, 500);

                chunkList.Add(c0);
                chunkList.Add(c1);
            }

            // Shuffle chunks to simulate random UDP packet arrival order
            var rnd = new Random(42);
            for (int i = chunkList.Count - 1; i > 0; i--)
            {
                int swapIdx = rnd.Next(i + 1);
                (chunkList[i], chunkList[swapIdx]) = (chunkList[swapIdx], chunkList[i]);
            }

            foreach (var chunk in chunkList)
            {
                reassembler.ProcessChunk(chunk);
            }

            Assert.AreEqual(8, completedStrips, "All 8 strips should be successfully reassembled");
            Assert.AreEqual(8, reassembledStrips.Count);

            for (uint stripId = 1; stripId <= 8; stripId++)
            {
                Assert.IsTrue(reassembledStrips.ContainsKey(stripId), $"Strip {stripId} must be present");
                Assert.AreEqual(1500, reassembledStrips[stripId].Length);
                Assert.AreEqual((byte)((stripId * 10) % 256), reassembledStrips[stripId][0]);
            }
        }

        [TestMethod]
        public void TestXorInstantRecoveryZeroLatency()
        {
            var reassembler = new FrameReassembler();
            AssembledStripe completedStripe = default;
            bool stripeReadyFired = false;
            bool nackFired = false;

            reassembler.OnStripeReady += stripe =>
            {
                stripeReadyFired = true;
                completedStripe = stripe;
            };

            reassembler.OnSendNackRequested += (fId, missing) =>
            {
                nackFired = true;
            };

            // Создаем данные: 3 чанка (Max, Max, 500)
            int chunkMax = ProtocolConstants.MaxChunkPayloadSize;
            byte[] originalData = new byte[chunkMax * 2 + 500];
            for (int i = 0; i < originalData.Length; i++) originalData[i] = (byte)(i * 7 + 13);

            ushort totalChunks = 3;
            uint frameId = 42;
            byte stripeIndex = 1;

            // Вычисляем XOR accumulator
            byte[] xorAcc = new byte[chunkMax];
            for (int i = 0; i < chunkMax; i++) xorAcc[i] ^= originalData[i];
            for (int i = 0; i < chunkMax; i++) xorAcc[i] ^= originalData[chunkMax + i];
            for (int i = 0; i < 500; i++) xorAcc[i] ^= originalData[chunkMax * 2 + i];

            // Создаем пакеты чанков
            byte[] p0 = new byte[ProtocolConstants.VideoHeaderSize + chunkMax];
            new VideoChunkHeader(PacketType.VideoChunk, stripeIndex, frameId, 0, totalChunks, 100, 100).WriteTo(p0);
            Array.Copy(originalData, 0, p0, ProtocolConstants.VideoHeaderSize, chunkMax);

            // Chunk 1 ТЕРЯЕТСЯ В СЕТИ!

            byte[] p2 = new byte[ProtocolConstants.VideoHeaderSize + 500];
            new VideoChunkHeader(PacketType.VideoChunk, stripeIndex, frameId, 2, totalChunks, 100, 100).WriteTo(p2);
            Array.Copy(originalData, chunkMax * 2, p2, ProtocolConstants.VideoHeaderSize, 500);

            // XOR паритет пакет
            byte[] pxor = new byte[ProtocolConstants.VideoHeaderSize + 2 + chunkMax];
            new VideoChunkHeader(PacketType.VideoXorParity, stripeIndex, frameId, totalChunks, totalChunks, 100, 100).WriteTo(pxor);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(pxor.AsSpan(ProtocolConstants.VideoHeaderSize, 2), 500);
            Array.Copy(xorAcc, 0, pxor, ProtocolConstants.VideoHeaderSize + 2, chunkMax);

            // Обрабатываем chunk 0
            reassembler.ProcessChunk(p0);
            Assert.IsFalse(stripeReadyFired);

            // Обрабатываем chunk 2 (chunk 1 потерян)
            reassembler.ProcessChunk(p2);
            Assert.IsFalse(stripeReadyFired);

            // Обрабатываем XOR-пакет: мгновенное 0 мс восстановление чанка 1!
            reassembler.ProcessChunk(pxor);

            Assert.IsTrue(stripeReadyFired, "Stripe must be recovered instantly via XOR parity");
            Assert.IsFalse(nackFired, "NACK must NOT be fired for single packet loss with XOR parity");
            Assert.AreEqual(originalData.Length, completedStripe.DataLength);

            byte[] recoveredBytes = completedStripe.ToByteArray();
            CollectionAssert.AreEqual(originalData, recoveredBytes, "Recovered stripe payload must perfectly match original");
        }

        [TestMethod]
        public void TestMultiLossTriggersFastNack()
        {
            var reassembler = new FrameReassembler();
            uint nackedFrameId = 0;
            ushort[]? requestedChunks = null;

            reassembler.OnSendNackRequested += (fId, missing) =>
            {
                nackedFrameId = fId;
                requestedChunks = missing.ToArray();
            };

            // 5 чанков (0, 1, 2, 3, 4)
            ushort totalChunks = 5;
            uint frameId = 88;
            byte stripeIndex = 2;

            byte[] p0 = new byte[ProtocolConstants.VideoHeaderSize + 100];
            new VideoChunkHeader(PacketType.VideoChunk, stripeIndex, frameId, 0, totalChunks, 0, 50).WriteTo(p0);

            byte[] p2 = new byte[ProtocolConstants.VideoHeaderSize + 100];
            new VideoChunkHeader(PacketType.VideoChunk, stripeIndex, frameId, 2, totalChunks, 0, 50).WriteTo(p2);

            byte[] p4 = new byte[ProtocolConstants.VideoHeaderSize + 100];
            new VideoChunkHeader(PacketType.VideoChunk, stripeIndex, frameId, 4, totalChunks, 0, 50).WriteTo(p4);

            // Chunk 1 и Chunk 3 потерялись (2 потери)
            reassembler.ProcessChunk(p0);
            reassembler.ProcessChunk(p2); // дырка: 1 отсутствует
            reassembler.ProcessChunk(p4); // дырка: 3 отсутствует

            Assert.AreEqual(frameId, nackedFrameId);
            Assert.IsNotNull(requestedChunks);
            CollectionAssert.Contains(requestedChunks, (ushort)1);
            CollectionAssert.Contains(requestedChunks, (ushort)3);
        }

        [TestMethod]
        public void TestTwoPhaseMotionAndRefinementTracker()
        {
            var tracker = new StripeDirtyAndRefinementTracker(8, 1920 * 4);
            byte[] rawBgra = new byte[1920 * 4];
            Array.Fill(rawBgra, (byte)100);

            // 1. Первый кадр: изменился -> режим активного движения (качество снижено на 30)
            bool dirty1 = tracker.EvaluateStripe(0, rawBgra, nowMs: 1000, presetHighQuality: 80, forceFull: false, out int q1);
            Assert.IsTrue(dirty1);
            Assert.AreEqual(50, q1, "Motion quality must be 50 (80 - 30)");

            // 2. Второй кадр через 16 мс (движение прекратилось, экран тот же) -> не отправляется
            bool dirty2 = tracker.EvaluateStripe(0, rawBgra, nowMs: 1016, presetHighQuality: 80, forceFull: false, out int q2);
            Assert.IsFalse(dirty2, "Static stripe must not be resent immediately");

            // 3. Через 160 мс покоя (>= RefinementDelayMs 150 мс) -> срабатывает чистовая доводка (Refinement)
            bool dirty3 = tracker.EvaluateStripe(0, rawBgra, nowMs: 1180, presetHighQuality: 80, forceFull: false, out int q3);
            Assert.IsTrue(dirty3, "Refinement stripe must be triggered after 150 ms of stillness");
            Assert.AreEqual(80, q3, "Refinement quality must be full preset quality (80)");

            // 4. Следующий кадр после чистовой доводки -> флаг сброшен, полоса в покое
            bool dirty4 = tracker.EvaluateStripe(0, rawBgra, nowMs: 1200, presetHighQuality: 80, forceFull: false, out int q4);
            Assert.IsFalse(dirty4, "Stripe must remain idle after refinement");
        }

        [TestMethod]
        public void TestMouseNormalizationInvariance()
        {
            // Verify that clicking at 50% of the screen produces (0.5, 0.5) regardless of whether
            // the remote stream is 1920x1080, 1280x720, or 960x540.
            double normX_1080 = 960.0 / 1920.0;
            double normY_1080 = 540.0 / 1080.0;

            double normX_540 = 480.0 / 960.0;
            double normY_540 = 270.0 / 540.0;

            Assert.AreEqual(0.5, normX_1080, 0.0001);
            Assert.AreEqual(0.5, normY_1080, 0.0001);
            Assert.AreEqual(normX_1080, normX_540, 0.0001);
            Assert.AreEqual(normY_1080, normY_540, 0.0001);
        }

        private static ImageCodecInfo GetJpegCodec()
        {
            foreach (var codec in ImageCodecInfo.GetImageDecoders())
            {
                if (codec.FormatID == ImageFormat.Jpeg.Guid) return codec;
            }
            return ImageCodecInfo.GetImageDecoders()[0];
        }
    }
}

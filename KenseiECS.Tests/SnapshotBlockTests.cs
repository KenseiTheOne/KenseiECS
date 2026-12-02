using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using NUnit.Framework;

namespace KenseiECS.Tests {
    // WorldSerializer moves the records made of raw bytes (the entity table, the free-slot list, the
    // components without a formatter) through a buffer, many at a time. The stream and what Load does
    // with it are the ones of reading and writing them one by one: these tests are about the edges of
    // the buffer.
    [TestFixture]
    public class SnapshotBlockTests {
        private struct SbA : IComponent { public int V; public float F; }
        private struct SbB : IComponent { public long L; }
        private struct SbTag : IComponent { }

        // Larger than the serializer's buffer: written and read one by one.
        [StructLayout(LayoutKind.Sequential, Size = 40000)]
        private struct SbHuge : IComponent { public int V; }

        private struct SbText : IComponent { public string S; }

        private sealed class TextFormatter : IComponentFormatter<SbText> {
            public void Write(BinaryWriter writer, ref SbText c) => writer.Write(c.S ?? "");
            public void Read(BinaryReader reader, out SbText c) => c = new SbText { S = reader.ReadString() };
        }

        // A stream that gives at most `chunk` bytes per Read, as a network or compressed stream may.
        private sealed class ShortReadStream : Stream {
            private readonly MemoryStream _inner;
            private readonly int _chunk;

            public ShortReadStream(byte[] data, int chunk) {
                _inner = new MemoryStream(data);
                _chunk = chunk;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => _inner.Length;
            public override long Position { get => _inner.Position; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, Math.Min(count, _chunk));
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        private static WorldSerializer Serializer() {
            var serializer = new WorldSerializer();
            serializer.Register<SbA>();
            serializer.Register<SbB>();
            serializer.Register<SbTag>();
            serializer.Register<SbHuge>();
            serializer.Register(new TextFormatter());
            return serializer;
        }

        // Entities with a mix of components, some destroyed (free slots) and some slots reused.
        private static World Build(int count, bool huge) {
            var world = new World();
            var made = new List<Entity>();
            for (int i = 0; i < count; i++) {
                var e = world.CreateEntity(new SbA { V = i, F = i * 0.5f });
                if (i % 2 == 0) world.Add(e, new SbB { L = i * 1000L });
                if (i % 3 == 0) world.Add(e, new SbTag());
                if (i % 5 == 0) world.Add(e, new SbText { S = "text " + i });
                if (huge && i % 7 == 0) world.Add(e, new SbHuge { V = i });
                made.Add(e);
            }
            for (int i = 0; i < made.Count; i += 4) {
                world.DestroyEntity(made[i]);
            }
            for (int i = 0; i < count / 8; i++) {
                world.CreateEntity(new SbB { L = -i });
            }
            return world;
        }

        private static string Describe(World world) {
            var sb = new System.Text.StringBuilder();
            foreach (var e in world.AliveEntities) {
                sb.Append(e.Index).Append('g').Append(e.Generation);
                if (world.Has<SbA>(e)) sb.Append(" A").Append(world.Get<SbA>(e).V).Append('/').Append(world.Get<SbA>(e).F);
                if (world.Has<SbB>(e)) sb.Append(" B").Append(world.Get<SbB>(e).L);
                if (world.Has<SbTag>(e)) sb.Append(" Tag");
                if (world.Has<SbHuge>(e)) sb.Append(" Huge").Append(world.Get<SbHuge>(e).V);
                if (world.Has<SbText>(e)) sb.Append(" T").Append(world.Get<SbText>(e).S);
                sb.Append('\n');
            }
            return sb.ToString();
        }

        private static byte[] Save(World world) {
            var stream = new MemoryStream();
            Serializer().Save(world, stream);
            return stream.ToArray();
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(50)]
        [TestCase(6000, Description = "more records of every kind than the buffer takes at once")]
        public void RoundTrip_RestoresEveryEntityAndComponent(int count) {
            var world = Build(count, huge: count <= 50);
            byte[] bytes = Save(world);

            var loaded = new World();
            Serializer().Load(loaded, new MemoryStream(bytes));

            Assert.That(Describe(loaded), Is.EqualTo(Describe(world)));
            Assert.That(Save(loaded), Is.EqualTo(bytes), "a world loaded from a snapshot saves the same snapshot");
        }

        [TestCase(1)]
        [TestCase(3)]
        [TestCase(7)]
        [TestCase(4096)]
        public void Load_FromAStreamThatReadsInSmallPieces_RestoresTheSame(int chunk) {
            var world = Build(2500, huge: false);
            byte[] bytes = Save(world);

            var loaded = new World();
            Serializer().Load(loaded, new ShortReadStream(bytes, chunk));

            Assert.That(Describe(loaded), Is.EqualTo(Describe(world)));
        }

        // A snapshot cut short at any byte: Load reports the end of the stream, and what it restored
        // before the end is whole (no entity has a component with a value the saved world did not have).
        [Test]
        public void Load_OfASnapshotCutAtAnyByte_ThrowsEndOfStream_AndRestoresOnlyWholeComponents() {
            var world = Build(24, huge: false);
            byte[] bytes = Save(world);
            var saved = new HashSet<string>(Describe(world).Split('\n'));

            for (int cut = 0; cut < bytes.Length; cut++) {
                var loaded = new World();
                var stream = new MemoryStream(bytes, 0, cut);
                Assert.That(() => Serializer().Load(loaded, stream), Throws.InstanceOf<EndOfStreamException>(), "cut at " + cut);
                foreach (string line in Describe(loaded).Split('\n')) {
                    // An entity restored so far has a prefix of its components, each with its saved value.
                    if (line.Length == 0) {
                        continue;
                    }
                    bool whole = false;
                    foreach (string full in saved) {
                        if (IsSubsetOf(line, full)) {
                            whole = true;
                            break;
                        }
                    }
                    Assert.That(whole, Is.True, "cut at " + cut + ": \"" + line + "\" is not part of a saved entity");
                }
            }
        }

        // Same handle, and every component of `partial` is one of `full` with the same value.
        private static bool IsSubsetOf(string partial, string full) {
            string[] p = partial.Split(' ');
            string[] f = full.Split(' ');
            if (p[0] != f[0]) {
                return false;
            }
            for (int i = 1; i < p.Length; i++) {
                if (Array.IndexOf(f, p[i], 1) < 0) {
                    return false;
                }
            }
            return true;
        }

        [Test]
        public void Load_OfASnapshotCutInsideAComponent_NamesTheComponent() {
            var world = new World();
            world.CreateEntity(new SbB { L = 7 });
            byte[] bytes = Save(world);

            // The last 8 bytes are the component's value: cut inside it.
            var loaded = new World();
            Assert.That(() => Serializer().Load(loaded, new MemoryStream(bytes, 0, bytes.Length - 3)),
                Throws.InstanceOf<EndOfStreamException>().With.Message.Contains("SbB"));

            // The 4 bytes before it are the entity index: a cut inside those is the reader's own end of
            // stream, as for any number it cannot read.
            loaded = new World();
            Assert.That(() => Serializer().Load(loaded, new MemoryStream(bytes, 0, bytes.Length - 10)),
                Throws.InstanceOf<EndOfStreamException>().With.Message.Not.Contains("SbB"));
        }

        [Test]
        public void Save_DuringADestroy_WritesTheWorldWithoutTheDyingEntity_AsBefore() {
            // The counts tell Save that an entity is being destroyed (its slot is neither a saved
            // entity nor free): the slower path that looks at every slot.
            var world = Build(40, huge: false);
            var victim = world.CreateEntity(new SbA { V = 12345 });
            world.Add(victim, new SbB { L = 6789 });
            byte[] during = null;
            var listener = new SaveOnRemoved { World = world, Save = () => during = Save(world) };
            world.Pool<SbA>().AddListener(listener);

            world.DestroyEntity(victim);
            world.Pool<SbA>().RemoveListener(listener);

            Assert.That(during, Is.Not.Null, "test setup: the listener saved");
            var loaded = new World();
            Serializer().Load(loaded, new MemoryStream(during));
            Assert.That(Describe(loaded), Is.EqualTo(Describe(world)), "the snapshot taken during the destroy is the world after it");
        }

        private sealed class SaveOnRemoved : IComponentListener<SbA> {
            public World World;
            public Action Save;
            private bool _done;

            public void OnAdded(int entityIndex, ref SbA component) {
            }

            public void OnRemoved(int entityIndex, ref SbA component) {
                if (!_done) {
                    _done = true;
                    Save();
                }
            }
        }
    }
}

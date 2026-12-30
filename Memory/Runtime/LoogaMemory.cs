using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;

namespace LoogaSoft.NativeMemory
{
    /// <summary>
    /// The shared place for large data of the Looga tools, outside the script heap. The script heap of Unity never gives
    /// memory back, so large arrays that a tool makes again at each script reload grow it a little each time.
    /// </summary>
    /// <remarks>
    /// Each block has an owner name. The list of the blocks is not script data. The editor gives its address to the scripts
    /// after a reload. They find the blocks that the old scripts did not free, free them, and name their owners in the
    /// console. Usually <see cref="LoogaArray{T}"/> is the type to use. All methods can run on each thread.
    /// </remarks>
    public static unsafe class LoogaMemory
    {
        private const int Alignment = 16;
        private const double BytesPerMegabyte = 1024.0 * 1024.0;

        private struct Registry
        {
            public Block* First;
            public long Bytes;
            public int Count;
        }

        // Stands in front of the data of each block. Its size is a multiple of the alignment.
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Size = 64)]
        private struct Block
        {
            public Block* Next;
            public Block* Previous;
            public long Bytes;
            public FixedString32Bytes Owner;
        }

        private static readonly object s_gate = new();
        // Each load of the scripts has its own list. It stays after the unload, for the scripts of the next load.
        private static readonly Registry* s_registry = NewRegistry();

        /// <summary>The size of all blocks in bytes.</summary>
        public static long Bytes
        {
            get
            {
                lock (s_gate)
                {
                    return s_registry->Bytes;
                }
            }
        }

        /// <summary>The number of blocks.</summary>
        public static int Count
        {
            get
            {
                lock (s_gate)
                {
                    return s_registry->Count;
                }
            }
        }

        /// <summary>Makes a block. The data has any value until the first write.</summary>
        /// <param name="bytes">The size, larger than 0.</param>
        /// <param name="owner">A short name of the tool and the data, for reports. ASCII, 29 characters or less.</param>
        public static void* Allocate(long bytes, string owner)
        {
            if (bytes <= 0) throw new ArgumentOutOfRangeException(nameof(bytes));

            var name = new FixedString32Bytes();
            name.CopyFromTruncated(owner ?? "unknown");
            Block* block = null;
            lock (s_gate)
            {
                // A script reload can stop a thread at any place, but not in a finally part.
                try
                {
                }
                finally
                {
                    block = (Block*)UnsafeUtility.Malloc(bytes + sizeof(Block), Alignment, Allocator.Persistent);
                    if (block != null)
                    {
                        *block = new Block { Next = s_registry->First, Bytes = bytes, Owner = name };
                        if (s_registry->First != null) s_registry->First->Previous = block;
                        s_registry->First = block;
                        s_registry->Bytes += bytes;
                        s_registry->Count++;
                    }
                }
            }
            if (block == null) throw new OutOfMemoryException($"No memory for {bytes} bytes ({owner}).");
            return block + 1;
        }

        /// <summary>Frees a block of <see cref="Allocate"/>. Null is allowed.</summary>
        public static void Free(void* data)
        {
            if (data == null) return;

            lock (s_gate)
            {
                try
                {
                }
                finally
                {
                    Remove(s_registry, (Block*)data - 1);
                }
            }
        }

        /// <summary>Lists the owners with the size of their blocks, the largest first.</summary>
        public static string Describe()
        {
            var owners = new Dictionary<string, (long Bytes, int Count)>();
            lock (s_gate)
            {
                for (Block* block = s_registry->First; block != null; block = block->Next)
                {
                    Add(owners, block);
                }
            }
            return Describe(owners);
        }

        /// <summary>
        /// The address of the list of blocks, for the scripts after a reload. The scripts of this load must not use the
        /// blocks after <see cref="FreeLeftovers"/> has the address.
        /// </summary>
        internal static long RegistryAddress => (long)s_registry;

        /// <summary>
        /// Frees the blocks that the scripts before a reload left, and their list. Returns the owners, or null without a
        /// block.
        /// </summary>
        internal static string FreeLeftovers(long address)
        {
            var registry = (Registry*)address;
            var owners = new Dictionary<string, (long Bytes, int Count)>();
            while (registry->First != null)
            {
                Add(owners, registry->First);
                Remove(registry, registry->First);
            }
            UnsafeUtility.Free(registry, Allocator.Persistent);
            return owners.Count == 0 ? null : Describe(owners);
        }

        // For tests: moves a block into a list as the scripts before a reload leave it. Returns the address of the list.
        internal static long MakeLeftover(int bytes, string owner)
        {
            Registry* registry = NewRegistry();
            var block = (Block*)UnsafeUtility.Malloc(bytes + sizeof(Block), Alignment, Allocator.Persistent);
            *block = new Block { Bytes = bytes, Owner = owner };
            *registry = new Registry { First = block, Bytes = bytes, Count = 1 };
            return (long)registry;
        }

        private static Registry* NewRegistry()
        {
            var registry = (Registry*)UnsafeUtility.Malloc(sizeof(Registry), Alignment, Allocator.Persistent);
            *registry = default;
            return registry;
        }

        private static void Remove(Registry* registry, Block* block)
        {
            if (block->Previous != null) block->Previous->Next = block->Next;
            else registry->First = block->Next;
            if (block->Next != null) block->Next->Previous = block->Previous;
            registry->Bytes -= block->Bytes;
            registry->Count--;
            UnsafeUtility.Free(block, Allocator.Persistent);
        }

        private static void Add(Dictionary<string, (long Bytes, int Count)> owners, Block* block)
        {
            string owner = block->Owner.ToString();
            owners.TryGetValue(owner, out (long Bytes, int Count) sum);
            owners[owner] = (sum.Bytes + block->Bytes, sum.Count + 1);
        }

        private static string Describe(Dictionary<string, (long Bytes, int Count)> owners)
        {
            var sorted = new List<KeyValuePair<string, (long Bytes, int Count)>>(owners);
            sorted.Sort((left, right) => right.Value.Bytes.CompareTo(left.Value.Bytes));
            var text = new StringBuilder();
            foreach (KeyValuePair<string, (long Bytes, int Count)> owner in sorted)
            {
                if (text.Length > 0) text.Append(", ");
                text.Append($"{owner.Key} {owner.Value.Bytes / BytesPerMegabyte:F1} MB ({owner.Value.Count})");
            }
            return text.ToString();
        }

#if UNITY_EDITOR
        // Change the number when the fields of Registry or Block change. The scripts before a reload can have the old layout.
        private const string HandoverKey = "LoogaMemory.Registry.1";

        [UnityEditor.InitializeOnLoadMethod]
        private static void TakeOver()
        {
            string address = UnityEditor.SessionState.GetString(HandoverKey, "");
            UnityEditor.SessionState.EraseString(HandoverKey);
            UnityEditor.AssemblyReloadEvents.beforeAssemblyReload += () => UnityEditor.SessionState.SetString(
                HandoverKey, RegistryAddress.ToString(CultureInfo.InvariantCulture));
            if (!long.TryParse(address, NumberStyles.Integer, CultureInfo.InvariantCulture, out long registry)) return;

            string leftovers = FreeLeftovers(registry);
            if (leftovers == null) return;

            Debug.LogWarning($"[LoogaMemory] The scripts before this reload did not free their memory. It is free now. Owners: {leftovers}");
        }
#endif
    }
}

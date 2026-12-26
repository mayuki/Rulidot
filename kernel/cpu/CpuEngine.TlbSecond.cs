// SPDX-License-Identifier: GPL-2.0-or-later
// Copyright (C) 2026 Mayuki Sawatari
//
// The pages that another page has put out of a TLB.
//
// The TLBs are looked into by the bits of a page's number that are the entry's place (CpuEngineOptions.TlbEntries:
// at 65,536 entries two pages 256 MiB apart share a place), and generated code, blocks made as CIL and the
// interpreter's forms all have that one look compiled into them. Two pages that share a place and are used in turn
// (V8's heap is chunks of 256 KiB at random addresses, a hundred of them, and each chunk's first page is its header;
// glibc's arenas are at multiples of 64 MiB; a thread's stack ends 256 MiB below the first thread's) put each other
// out at every use, and each time the page asked for was looked up in the guest's page tables again.
//
// So an entry that is put out by another page (and by nothing else: a flush empties what it names here too) goes
// to a small table of its kind, found by other bits of its page's number, and a miss looks there before it walks
// the page tables: the two entries change places. The look into the TLB itself stays what it is.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Rulidot.GuestCpu;

public sealed unsafe partial class CpuEngine
{
    /// <summary>
    /// The entries of each kind kept so: 256 (12 KiB a CPU), which two put-out pages seldom want the same place of.
    /// <c>RULIDOT_CPU_TLB_SECOND</c> has another number of them (a power of two), 0 none: every miss walks the
    /// page tables, to compare with.
    /// </summary>
    internal static readonly int s_second = SecondEntries();

    private static int SecondEntries()
    {
        int n = int.TryParse(Environment.GetEnvironmentVariable("RULIDOT_CPU_TLB_SECOND"), out int asked) ? asked : 256;
        return n <= 0 ? 0 : (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)Math.Min(n, 1 << 16));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Second
    {
        public ulong Tag, Addend; // as a TLB entry's (an empty one: all ones)
        public TlbAge Age;
    }

    /// <summary>What the forms as methods need to take an entry back themselves (LeftMissR, LeftMissW); the entries follow it.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct SecondHead
    {
        public ulong Mask;                 // the entries of a kind, less one
        public TlbAge* ReadAges, WriteAges;
        public int* WriteFirst, WriteNext, WriteOn;
    }

    private SecondHead* _secondAll;          // the head, and the entries behind it
    private SecondHead* _secondHead;         // for the forms; null: they leave every miss to the engine (FillTlb)
    private Second* _second;                 // s_second of reads, then as many of writes
    private bool _secondRead, _secondWrite;  // any put there since the kind's were emptied

    // (by the page's number without a tag, bits 44 to 51 of it: a flush, which names none, finds what has one)
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Second* SecondOf(bool write, ulong vpage)
        => _second + (write ? s_second : 0) + (int)((vpage << 20 >> 20) * 0x9E3779B97F4A7C15 >> 40 & (ulong)(s_second - 1));

    private void StartSecond()
    {
        if (s_second == 0) return;
        SecondHead* head = (SecondHead*)NativeMemory.AllocZeroed((nuint)(sizeof(SecondHead) + 2 * s_second * sizeof(Second)));
        _second = (Second*)(head + 1);
        new Span<byte>(_second, 2 * s_second * sizeof(Second)).Fill(0xFF);
        head->Mask = (ulong)(s_second - 1);
        head->ReadAges = _tlbAges;
        head->WriteAges = _tlbAges + Opt.TlbEntries;
        head->WriteFirst = _writeFirst; head->WriteNext = _writeNext; head->WriteOn = _writeOn;
        _secondAll = head;
    }

    /// <summary>
    /// Once the engine is made: whether the forms take an entry back themselves. Only where setting an entry is no
    /// more than that: no machine beside the engine whose page tables follow the TLB, no emulated host and no
    /// guest code that runs unchanged. Elsewhere the forms' misses are the engine's, which takes the entry back
    /// too (<see cref="FillTlb"/>).
    /// </summary>
    private void StartSecondForForms()
    {
        if (_secondAll != null && _alone && _vm is null && Emulated is null && !RunsUnchanged) _secondHead = _secondAll;
    }

    private void FreeSecond()
    {
        NativeMemory.Free(_secondAll);
        _secondAll = _secondHead = null;
        _second = null;
    }

    /// <summary>An entry of a TLB is about to hold another page: the page it holds is kept.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void PutOut(bool write, ulong* entry, int i)
    {
        // (a kept entry that was there is lost: its page walks the tables when it is asked for again)
        Second* s = SecondOf(write, entry[0] >> 12);
        s->Tag = entry[0];
        s->Addend = entry[1];
        s->Age = (write ? WriteAges : ReadAges)[i];
        if (write) _secondWrite = true; else _secondRead = true;
    }

    /// <summary>The page's entry of a kind, if it was put out and is kept: in the TLB again (and what was there, kept).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool BackIn(ulong vpage, bool write)
    {
        if (!(write ? _secondWrite : _secondRead)) return false;
        Second* s = SecondOf(write, vpage);
        if (s->Tag != vpage << 12) return false;
        byte* page = (byte*)(s->Tag + s->Addend);
        TlbAge age = s->Age;
        s->Tag = ulong.MaxValue;
        SetEntry(write, vpage, page, age.Age, age.Life);
        return true;
    }

    /// <summary>The page has an entry of this kind in the TLB from now on: none is kept for it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void DropSecond(bool write, ulong vpage)
    {
        if (!(write ? _secondWrite : _secondRead)) return;
        Second* s = SecondOf(write, vpage);
        if (s->Tag == vpage << 12) s->Tag = ulong.MaxValue;
    }

    /// <summary>The page's mapping may have changed: no entry is kept for it, of either kind and with whatever tag.</summary>
    private void FlushSecond(ulong vpage)
    {
        if (_secondRead && SecondOf(false, vpage) is var r && DataAddress(r->Tag) == vpage << 12) r->Tag = ulong.MaxValue;
        if (_secondWrite && SecondOf(true, vpage) is var w && DataAddress(w->Tag) == vpage << 12) w->Tag = ulong.MaxValue;
    }

    /// <summary>The kept entries of a kind go (with the TLB's): to an address space's memory first, where there is one.</summary>
    private void ClearSecond(bool write, List<ulong>? list = null)
    {
        if (!(write ? _secondWrite : _secondRead)) return;
        Second* s = _second + (write ? s_second : 0);
        if (list is not null)
            for (int i = 0; i < s_second; i++)
                if (s[i].Tag >> 48 == 0 && s[i].Age.Age < s[i].Age.Life && list.Count < SpaceEntries) // (neither empty nor of a tagged address: Leave)
                    list.Add(s[i].Tag >> 12 << 16 | (ulong)s[i].Age.Life << 8 | s[i].Age.Age);
        new Span<byte>(s, s_second * sizeof(Second)).Fill(0xFF);
        if (write) _secondWrite = false; else _secondRead = false;
    }

    /// <summary>No kept entry for writes holds the page of guest memory from now on (<see cref="Protect"/>).</summary>
    private void ProtectSecond(byte* source)
    {
        if (!_secondWrite) return;
        Second* s = _second + s_second;
        for (int i = 0; i < s_second; i++)
            if (s[i].Tag != ulong.MaxValue && s[i].Tag + s[i].Addend == (ulong)source) s[i].Tag = ulong.MaxValue;
    }
}

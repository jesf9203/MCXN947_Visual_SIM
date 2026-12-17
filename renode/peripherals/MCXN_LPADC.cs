//
// Modelo Renode del LPADC de la MCXN947 (ADC0 / ADC1).
//
// Lo que se modela:
//   - 4 triggers (TCTRL[0..3]), 15 comandos (CMDL/CMDH[1..15]) con LOOP y NEXT.
//   - Disparo por software (SWTRIG). La conversión termina en el acto.
//   - 2 FIFOs de resultados (RESFIFO[0..1]) de 8 entradas, con FCOUNT,
//     FWMARK, RDYn y FOFn; lado A a FIFO_SEL_A y lado B a FIFO_SEL_B.
//   - Interrupciones: FWMIE0/1, FOFIE0/1 y TCOMP_IE (fin de trigger).
//   - Calibración: STAT.CAL_RDY y GCC[n].RDY siempre listos, así que
//     LPADC_DoAutoCalibration() del SDK termina enseguida.
//   - CMDL.MODE: 0 = 12 bits (resultado en D[15:3], como el silicio),
//     1 = 16 bits.
//
// Los valores de los canales se fijan desde el monitor o un test:
//   adc0 SetChannelVoltage 2 1.65          canal 2A a 1.65 V (VRef = 3.3 V)
//   adc0 SetChannelVoltage 2 0.5 true      canal 2B
//   adc0 SetChannelCode 2 0x8000           código de 16 bits a fondo de escala
//   adc0 ReferenceVoltage 3.0
//
// No se modelan: disparos por hardware, comparadores (CMPEN/CV), promediado
// real (AVGS), DMA ni tiempos de conversión.
//
using System;
using System.Collections.Generic;
using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;

namespace Antmicro.Renode.Peripherals.Analog
{
    public class MCXN_LPADC : IDoubleWordPeripheral, IKnownSize
    {
        public MCXN_LPADC(IMachine machine)
        {
            IRQ = new GPIO();
            ReferenceVoltage = 3.3;
            codesA = new ushort[ChannelCount];
            codesB = new ushort[ChannelCount];
            fifos = new[] { new Queue<uint>(), new Queue<uint>() };
            Reset();
        }

        public long Size => 0x1000;

        public GPIO IRQ { get; }

        public double ReferenceVoltage { get; set; }

        /// <summary>Conversiones hechas desde el reset (útil en tests).</summary>
        public int ConversionCount { get; private set; }

        public void SetChannelCode(int channel, int code16, bool sideB = false)
        {
            if(!CheckChannel(channel))
            {
                return;
            }
            var code = (ushort)Math.Max(0, Math.Min(0xFFFF, code16));
            if(sideB)
            {
                codesB[channel] = code;
            }
            else
            {
                codesA[channel] = code;
            }
        }

        public void SetChannelVoltage(int channel, double volts, bool sideB = false)
        {
            // ADC ideal: código = floor(V / VRef * 2^16), saturado a 0xFFFF.
            var ratio = Math.Max(0.0, Math.Min(1.0, volts / ReferenceVoltage));
            SetChannelCode(channel, (int)Math.Min(0xFFFF, Math.Floor(ratio * 0x10000)), sideB);
        }

        public void Reset()
        {
            ctrl = stat = ie = de = cfg = pause = ofstrim = 0;
            tctrl = new uint[TriggerCount];
            fctrl = new uint[2];
            gcr = new uint[2];
            cmdl = new uint[CommandCount];
            cmdh = new uint[CommandCount];
            cv = new uint[4];
            calGar = new uint[0x40];
            calGbr = new uint[0x40];
            fifos[0].Clear();
            fifos[1].Clear();
            ConversionCount = 0;
            UpdateInterrupts();
        }

        public uint ReadDoubleWord(long offset)
        {
            switch(offset)
            {
            case VERID: return 0x0200000B;
            case PARAM: return ((uint)CommandCount << 24) | (4u << 16) | ((uint)FifoDepth << 8) | (uint)TriggerCount;
            case CTRL: return ctrl;
            case STAT: return ReadStat();
            case IE: return ie;
            case DE: return de;
            case CFG: return cfg;
            case PAUSE: return pause;
            case SWTRIG: return 0;
            case TSTAT: return 0;
            case OFSTRIM: return ofstrim;
            }
            if(InArray(offset, TCTRL_START, TriggerCount, 4, out var t)) { return tctrl[t]; }
            if(InArray(offset, FCTRL_START, 2, 4, out var f)) { return (fctrl[f] & ~FCOUNT_MASK) | (uint)fifos[f].Count; }
            if(InArray(offset, GCC_START, 2, 4, out _)) { return GCC_RDY; }
            if(InArray(offset, GCR_START, 2, 4, out var g)) { return gcr[g]; }
            if(InArray(offset, CMD_START, CommandCount, 8, out var c)) { return (offset - CMD_START) % 8 == 0 ? cmdl[c] : cmdh[c]; }
            if(InArray(offset, CV_START, 4, 4, out var v)) { return cv[v]; }
            if(InArray(offset, RESFIFO_START, 2, 4, out var r)) { return PopResult(r); }
            if(InArray(offset, CAL_GAR_START, 0x40, 4, out var a)) { return calGar[a]; }
            if(InArray(offset, CAL_GBR_START, 0x40, 4, out var b)) { return calGbr[b]; }

            this.Log(LogLevel.Warning, "Lectura de offset no modelado 0x{0:X}", offset);
            return 0;
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            switch(offset)
            {
            case CTRL: WriteCtrl(value); return;
            case STAT:
                stat &= ~(value & STAT_W1C);
                UpdateInterrupts();
                return;
            case IE: ie = value; UpdateInterrupts(); return;
            case DE: de = value; return;
            case CFG: cfg = value; return;
            case PAUSE: pause = value; return;
            case SWTRIG: SoftwareTrigger(value); return;
            case TSTAT: return;
            case OFSTRIM: ofstrim = value; return;
            }
            if(InArray(offset, TCTRL_START, TriggerCount, 4, out var t)) { tctrl[t] = value; return; }
            if(InArray(offset, FCTRL_START, 2, 4, out var f)) { fctrl[f] = value & ~FCOUNT_MASK; UpdateInterrupts(); return; }
            if(InArray(offset, GCR_START, 2, 4, out var g)) { gcr[g] = value; return; }
            if(InArray(offset, CMD_START, CommandCount, 8, out var c))
            {
                if((offset - CMD_START) % 8 == 0) { cmdl[c] = value; } else { cmdh[c] = value; }
                return;
            }
            if(InArray(offset, CV_START, 4, 4, out var v)) { cv[v] = value; return; }
            if(InArray(offset, CAL_GAR_START, 0x40, 4, out var a)) { calGar[a] = value; return; }
            if(InArray(offset, CAL_GBR_START, 0x40, 4, out var b)) { calGbr[b] = value; return; }

            this.Log(LogLevel.Warning, "Escritura a offset no modelado 0x{0:X} = 0x{1:X}", offset, value);
        }

        private void WriteCtrl(uint value)
        {
            if((value & CTRL_RST) != 0)
            {
                fifos[0].Clear();
                fifos[1].Clear();
                stat = 0;
            }
            if((value & CTRL_RSTFIFO0) != 0) { fifos[0].Clear(); }
            if((value & CTRL_RSTFIFO1) != 0) { fifos[1].Clear(); }
            // CAL_REQ, CALOFS y los RSTFIFO se completan en el acto y se leen como 0.
            ctrl = value & ~(CTRL_CAL_REQ | CTRL_CALOFS | CTRL_RSTFIFO0 | CTRL_RSTFIFO1);
            UpdateInterrupts();
        }

        private void SoftwareTrigger(uint value)
        {
            for(var trigger = 0; trigger < TriggerCount; trigger++)
            {
                if(((value >> trigger) & 1) == 0)
                {
                    continue;
                }
                if((ctrl & CTRL_ADCEN) == 0)
                {
                    this.Log(LogLevel.Warning, "Trigger {0} con el ADC deshabilitado (CTRL.ADCEN=0)", trigger);
                    continue;
                }
                RunTrigger(trigger);
            }
            UpdateInterrupts();
        }

        private void RunTrigger(int trigger)
        {
            var command = (int)((tctrl[trigger] >> 24) & 0xF);
            var fifoA = (int)((tctrl[trigger] >> 1) & 1);
            var fifoB = (int)((tctrl[trigger] >> 2) & 1);
            var guard = 0;

            while(command != 0 && guard++ < CommandCount)
            {
                var low = cmdl[command - 1];
                var high = cmdh[command - 1];
                var channel = (int)(low & 0x1F);
                var ctype = (low >> 5) & 0x3;
                var highRes = ((low >> 7) & 1) != 0;
                var loops = (int)((high >> 16) & 0xF);

                for(var loop = 0; loop <= loops; loop++)
                {
                    // CTYPE: 0 = A, 1 = B, 2 = diferencial (A-B), 3 = A y B.
                    if(ctype == 0 || ctype == 3)
                    {
                        Push(fifoA, Result(codesA, channel, highRes), command, loop, trigger);
                    }
                    if(ctype == 1 || ctype == 3)
                    {
                        Push(fifoB, Result(codesB, channel, highRes), command, loop, trigger);
                    }
                    if(ctype == 2)
                    {
                        var diff = channel < ChannelCount ? codesA[channel] - codesB[channel] : 0;
                        var code = (ushort)(short)Math.Max(short.MinValue, Math.Min(short.MaxValue, diff / 2));
                        Push(fifoA, highRes ? code : (uint)(code & 0xFFF8), command, loop, trigger);
                    }
                    ConversionCount++;
                }
                command = (int)((high >> 24) & 0xF);
            }

            if(((ie >> (16 + trigger)) & 1) != 0)
            {
                stat |= STAT_TCOMP_INT;
            }
        }

        private uint Result(ushort[] codes, int channel, bool highRes)
        {
            var code = channel < ChannelCount ? codes[channel] : (ushort)0;
            // 12 bits: el silicio entrega el resultado alineado en D[15:3].
            return highRes ? code : (uint)((code >> 4) << 3);
        }

        private void Push(int fifo, uint data, int command, int loop, int trigger)
        {
            if(fifos[fifo].Count >= FifoDepth)
            {
                stat |= fifo == 0 ? STAT_FOF0 : STAT_FOF1;
                this.Log(LogLevel.Warning, "FIFO {0} desbordada, se descarta un resultado", fifo);
                return;
            }
            var entry = RESFIFO_VALID | ((uint)command << 24) | ((uint)loop << 20) | ((uint)trigger << 16) | (data & 0xFFFF);
            fifos[fifo].Enqueue(entry);
        }

        private uint PopResult(int fifo)
        {
            if(fifos[fifo].Count == 0)
            {
                return 0; // VALID = 0
            }
            var value = fifos[fifo].Dequeue();
            UpdateInterrupts();
            return value;
        }

        private uint ReadStat()
        {
            var value = stat | STAT_CAL_RDY;
            if(Ready(0)) { value |= STAT_RDY0; }
            if(Ready(1)) { value |= STAT_RDY1; }
            return value;
        }

        private bool Ready(int fifo)
        {
            var watermark = (int)((fctrl[fifo] >> 16) & 0xF);
            return fifos[fifo].Count > watermark;
        }

        private void UpdateInterrupts()
        {
            var irq = ((ie & IE_FWMIE0) != 0 && Ready(0))
                || ((ie & IE_FWMIE1) != 0 && Ready(1))
                || ((ie & IE_FOFIE0) != 0 && (stat & STAT_FOF0) != 0)
                || ((ie & IE_FOFIE1) != 0 && (stat & STAT_FOF1) != 0)
                || (stat & STAT_TCOMP_INT) != 0;
            IRQ.Set(irq);
        }

        private bool CheckChannel(int channel)
        {
            if(channel < 0 || channel >= ChannelCount)
            {
                this.Log(LogLevel.Warning, "Canal {0} fuera de rango (0-{1})", channel, ChannelCount - 1);
                return false;
            }
            return true;
        }

        private static bool InArray(long offset, long start, int count, int step, out int index)
        {
            index = (int)((offset - start) / step);
            return offset >= start && offset < start + (long)count * step;
        }

        private uint ctrl, stat, ie, de, cfg, pause, ofstrim;
        private uint[] tctrl, fctrl, gcr, cmdl, cmdh, cv, calGar, calGbr;
        private readonly ushort[] codesA;
        private readonly ushort[] codesB;
        private readonly Queue<uint>[] fifos;

        private const int ChannelCount = 32;
        private const int TriggerCount = 4;
        private const int CommandCount = 15;
        private const int FifoDepth = 8;

        private const long VERID = 0x00;
        private const long PARAM = 0x04;
        private const long CTRL = 0x10;
        private const long STAT = 0x14;
        private const long IE = 0x18;
        private const long DE = 0x1C;
        private const long CFG = 0x20;
        private const long PAUSE = 0x24;
        private const long SWTRIG = 0x34;
        private const long TSTAT = 0x38;
        private const long OFSTRIM = 0x40;
        private const long TCTRL_START = 0xA0;
        private const long FCTRL_START = 0xE0;
        private const long GCC_START = 0xF0;
        private const long GCR_START = 0xF8;
        private const long CMD_START = 0x100;
        private const long CV_START = 0x200;
        private const long RESFIFO_START = 0x300;
        private const long CAL_GAR_START = 0x400;
        private const long CAL_GBR_START = 0x500;

        private const uint CTRL_ADCEN = 0x1;
        private const uint CTRL_RST = 0x2;
        private const uint CTRL_CAL_REQ = 0x8;
        private const uint CTRL_CALOFS = 0x10;
        private const uint CTRL_RSTFIFO0 = 0x100;
        private const uint CTRL_RSTFIFO1 = 0x200;

        private const uint STAT_RDY0 = 0x1;
        private const uint STAT_FOF0 = 0x2;
        private const uint STAT_RDY1 = 0x4;
        private const uint STAT_FOF1 = 0x8;
        private const uint STAT_TEXC_INT = 0x100;
        private const uint STAT_TCOMP_INT = 0x200;
        private const uint STAT_CAL_RDY = 0x400;
        private const uint STAT_W1C = STAT_FOF0 | STAT_FOF1 | STAT_TEXC_INT | STAT_TCOMP_INT;

        private const uint IE_FWMIE0 = 0x1;
        private const uint IE_FOFIE0 = 0x2;
        private const uint IE_FWMIE1 = 0x4;
        private const uint IE_FOFIE1 = 0x8;

        private const uint FCOUNT_MASK = 0x1F;
        private const uint GCC_RDY = 1u << 24;
        private const uint RESFIFO_VALID = 1u << 31;
    }
}

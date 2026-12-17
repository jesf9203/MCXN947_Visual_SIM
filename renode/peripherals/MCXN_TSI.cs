//
// Modelo Renode del TSI v6 (touch capacitivo) de la MCXN947.
//
// Solo modo self-capacitance con disparo por software, que es lo que usa
// el firmware de referencia (frdm_mcxn947_baremetal, src/touch.c):
//   - GENCS.SWTS con GENCS.TSIEN=1 hace un escaneo inmediato del canal
//     CONFIG.TSICH: DATA.TSICNT = cuenta del canal y DATA.EOSF = 1.
//   - GENCS.ESOR=1 levanta EndOfScanIRQ mientras EOSF=1.
//   - TSHD (umbral bajo 15:0, alto 31:16): fuera de rango -> DATA.OUTRGF y,
//     con GENCS.OUTRG_EN, OutOfRangeIRQ.
//   - EOSF / OUTRGF / OVERRUNF de DATA se borran escribiendo 1.
//
// Desde el monitor o un test:
//   tsi Touch 3 true          dedo sobre el canal 3
//   tsi Touch 3 false         se retira el dedo
//   tsi IdleCount 3360        cuenta en reposo (todos los canales)
//   tsi TouchDelta 400        cuentas que suma un toque
//   tsi SetCount 3 5000       fija la cuenta exacta de un canal
//
using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;

namespace Antmicro.Renode.Peripherals.Sensors
{
    public class MCXN_TSI : IDoubleWordPeripheral, IKnownSize
    {
        public MCXN_TSI(IMachine machine)
        {
            EndOfScanIRQ = new GPIO();
            OutOfRangeIRQ = new GPIO();
            IdleCount = 3360;
            TouchDelta = 400;
            Reset();
        }

        public long Size => 0x1000;

        public GPIO EndOfScanIRQ { get; }
        public GPIO OutOfRangeIRQ { get; }

        public int IdleCount { get; set; }
        public int TouchDelta { get; set; }

        /// <summary>Escaneos completados desde el reset (útil en tests).</summary>
        public int ScanCount { get; private set; }

        public void Touch(int channel, bool touched)
        {
            if(CheckChannel(channel))
            {
                touchedChannels[channel] = touched;
                this.Log(LogLevel.Info, "Canal {0}: {1}", channel, touched ? "tocado" : "libre");
            }
        }

        public void SetCount(int channel, int count)
        {
            if(CheckChannel(channel))
            {
                fixedCounts[channel] = count;
            }
        }

        public void ClearCount(int channel)
        {
            if(CheckChannel(channel))
            {
                fixedCounts[channel] = null;
            }
        }

        public void Reset()
        {
            config = 0;
            tshd = 0;
            gencs = 0;
            data = 0;
            misc = 0;
            trig = 0;
            other = new uint[0x40];
            ScanCount = 0;
            touchedChannels = new bool[ChannelCount];
            fixedCounts = new int?[ChannelCount];
            UpdateInterrupts();
        }

        public uint ReadDoubleWord(long offset)
        {
            switch(offset)
            {
            case CONFIG: return config;
            case TSHD: return tshd;
            case GENCS: return gencs & ~GENCS_SWTS;
            case DATA: return data;
            case MISC: return misc;
            case TRIG: return trig;
            }
            if(offset < 0x100)
            {
                return other[offset / 4];
            }
            this.Log(LogLevel.Warning, "Lectura de offset no modelado 0x{0:X}", offset);
            return 0;
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            switch(offset)
            {
            case CONFIG:
                config = value;
                return;
            case TSHD:
                tshd = value;
                return;
            case GENCS:
                gencs = value & ~GENCS_SWTS;
                if((value & GENCS_SWTS) != 0)
                {
                    StartScan();
                }
                UpdateInterrupts();
                return;
            case DATA:
                // Flags de 1 para borrar; el resto (TSICNT) es de solo lectura.
                data &= ~(value & DATA_FLAGS);
                UpdateInterrupts();
                return;
            case MISC:
                misc = value;
                return;
            case TRIG:
                trig = value;
                return;
            }
            if(offset < 0x100)
            {
                other[offset / 4] = value;
                return;
            }
            this.Log(LogLevel.Warning, "Escritura a offset no modelado 0x{0:X} = 0x{1:X}", offset, value);
        }

        private void StartScan()
        {
            if((gencs & GENCS_TSIEN) == 0)
            {
                this.Log(LogLevel.Warning, "Disparo de escaneo con el TSI deshabilitado (GENCS.TSIEN=0)");
                return;
            }
            var channel = (int)((config >> 1) & 0x1F);
            var count = CountFor(channel);
            if((data & DATA_EOSF) != 0)
            {
                data |= DATA_OVERRUNF;
            }
            data = (data & ~0xFFFFu) | (uint)(count & 0xFFFF);
            data |= DATA_EOSF;

            var low = tshd & 0xFFFF;
            var high = tshd >> 16;
            if(tshd != 0 && (count < low || count > high))
            {
                data |= DATA_OUTRGF;
            }
            ScanCount++;
            this.Log(LogLevel.Noisy, "Escaneo canal {0}: {1} cuentas", channel, count);
        }

        private int CountFor(int channel)
        {
            if(channel >= ChannelCount)
            {
                return IdleCount;
            }
            if(fixedCounts[channel].HasValue)
            {
                return fixedCounts[channel].Value;
            }
            return IdleCount + (touchedChannels[channel] ? TouchDelta : 0);
        }

        private void UpdateInterrupts()
        {
            EndOfScanIRQ.Set((gencs & GENCS_ESOR) != 0 && (data & DATA_EOSF) != 0);
            OutOfRangeIRQ.Set((gencs & GENCS_OUTRG_EN) != 0 && (data & DATA_OUTRGF) != 0);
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

        private uint config, tshd, gencs, data, misc, trig;
        private uint[] other;
        private bool[] touchedChannels;
        private int?[] fixedCounts;

        private const int ChannelCount = 25;

        private const long CONFIG = 0x00;
        private const long TSHD = 0x04;
        private const long GENCS = 0x08;
        private const long DATA = 0x100;
        private const long MISC = 0x108;
        private const long TRIG = 0x10C;

        private const uint GENCS_TSIEN = 0x20;
        private const uint GENCS_SWTS = 0x80;
        private const uint GENCS_ESOR = 0x08000000;
        private const uint GENCS_OUTRG_EN = 0x40000000;

        private const uint DATA_EOSF = 0x08000000;
        private const uint DATA_OVERRUNF = 0x20000000;
        private const uint DATA_OUTRGF = 0x40000000;
        private const uint DATA_FLAGS = DATA_EOSF | DATA_OVERRUNF | DATA_OUTRGF;
    }
}

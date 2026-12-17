//
// Modelo Renode del GPIO de la MCXN947 (IP "RGPIO" de NXP).
//
// Registros modelados (offsets del SDK, PERI_GPIO.h):
//   VERID 0x00, PARAM 0x04, LOCK 0x0C, PCNS/ICNS/PCNP/ICNP 0x10-0x1C
//   PDOR 0x40, PSOR 0x44, PCOR 0x48, PTOR 0x4C, PDIR 0x50, PDDR 0x54, PIDR 0x58
//   PDR[32] 0x60 (un byte por pin), ICR[32] 0x80, GICLR 0x100, GICHR 0x104
//   ISFR[2] 0x120
//
// Salidas: los pines configurados como salida (PDDR=1) se propagan a
// Connections[n] (p. ej. a un Miscellaneous.LED).
// Entradas: OnGPIO(n, valor) desde un Button, un script o el monitor
// ("gpio0 OnGPIO 23 true").
// Interrupciones: ICR[n].IRQC (nivel/flanco), ICR[n].IRQS elige la línea
// IRQ0 o IRQ1 (GPIOx0_IRQn / GPIOx1_IRQn). ISF se borra escribiendo 1.
// Las peticiones de DMA (IRQC 1-3) solo levantan el flag, no hay DMA.
//
using System;
using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;

namespace Antmicro.Renode.Peripherals.GPIOPort
{
    [AllowedTranslations(AllowedTranslation.ByteToDoubleWord | AllowedTranslation.WordToDoubleWord)]
    public class MCXN_GPIO : BaseGPIOPort, IDoubleWordPeripheral, IKnownSize
    {
        public MCXN_GPIO(IMachine machine) : base(machine, PinCount)
        {
            IRQ0 = new GPIO();
            IRQ1 = new GPIO();
            icr = new uint[PinCount];
            Reset();
        }

        public long Size => 0x1000;

        public GPIO IRQ0 { get; }
        public GPIO IRQ1 { get; }

        /// <summary>Nivel de salida actual (PDOR) de un pin, para scripts y tests.</summary>
        public bool GetOutput(int pin)
        {
            return ((pdor >> pin) & 1) != 0;
        }

        /// <summary>true si el pin está configurado como salida (PDDR).</summary>
        public bool IsOutput(int pin)
        {
            return ((pddr >> pin) & 1) != 0;
        }

        public override void Reset()
        {
            base.Reset();
            pdor = 0;
            pddr = 0;
            pidr = 0;
            lockReg = 0;
            pcns = icns = pcnp = icnp = 0;
            Array.Clear(icr, 0, icr.Length);
            IRQ0.Unset();
            IRQ1.Unset();
        }

        public override void OnGPIO(int number, bool value)
        {
            if(number < 0 || number >= PinCount)
            {
                this.Log(LogLevel.Warning, "Pin {0} fuera de rango", number);
                return;
            }
            var previous = State[number];
            base.OnGPIO(number, value);
            EvaluatePinInterrupt(number, previous, value);
            UpdateInterrupts();
        }

        public uint ReadDoubleWord(long offset)
        {
            switch(offset)
            {
            case VERID: return 0x03000000;              // versión 3.0
            case PARAM: return 0x00000002;              // 2 líneas de interrupción
            case LOCK: return lockReg;
            case PCNS: return pcns;
            case ICNS: return icns;
            case PCNP: return pcnp;
            case ICNP: return icnp;
            case PDOR: return pdor;
            case PSOR:
            case PCOR:
            case PTOR:
                return 0;
            case PDIR: return ReadPins();
            case PDDR: return pddr;
            case PIDR: return pidr;
            case GICLR:
            case GICHR:
                return 0;
            case ISFR0: return InterruptFlags(0);
            case ISFR1: return InterruptFlags(1);
            }

            if(offset >= PDR_START && offset < PDR_START + PinCount)
            {
                // 4 pines por palabra (PDR es un arreglo de bytes).
                var first = (int)(offset - PDR_START);
                var pins = ReadPins();
                uint result = 0;
                for(var i = 0; i < 4; i++)
                {
                    result |= ((pins >> (first + i)) & 1u) << (8 * i);
                }
                return result;
            }
            if(offset >= ICR_START && offset < ICR_START + 4 * PinCount)
            {
                return icr[(offset - ICR_START) / 4];
            }

            this.Log(LogLevel.Warning, "Lectura de offset no modelado 0x{0:X}", offset);
            return 0;
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            switch(offset)
            {
            case LOCK: lockReg = value & 0xF; return;
            case PCNS: pcns = value; return;
            case ICNS: icns = value & 0x3; return;
            case PCNP: pcnp = value; return;
            case ICNP: icnp = value & 0x3; return;
            case PDOR: SetOutputs(value); return;
            case PSOR: SetOutputs(pdor | value); return;
            case PCOR: SetOutputs(pdor & ~value); return;
            case PTOR: SetOutputs(pdor ^ value); return;
            case PDDR: pddr = value; SetOutputs(pdor); return;
            case PIDR: pidr = value; return;
            case GICLR: GlobalInterruptControl(0, value); return;
            case GICHR: GlobalInterruptControl(16, value); return;
            case ISFR0: ClearFlags(0, value); return;
            case ISFR1: ClearFlags(1, value); return;
            case VERID:
            case PARAM:
            case PDIR:
                this.Log(LogLevel.Warning, "Escritura a registro de solo lectura 0x{0:X}", offset);
                return;
            }

            if(offset >= PDR_START && offset < PDR_START + PinCount)
            {
                var first = (int)(offset - PDR_START);
                var newPdor = pdor;
                for(var i = 0; i < 4 && first + i < PinCount; i++)
                {
                    var bit = 1u << (first + i);
                    newPdor = ((value >> (8 * i)) & 1u) != 0 ? (newPdor | bit) : (newPdor & ~bit);
                }
                SetOutputs(newPdor);
                return;
            }
            if(offset >= ICR_START && offset < ICR_START + 4 * PinCount)
            {
                WriteIcr((int)((offset - ICR_START) / 4), value);
                return;
            }

            this.Log(LogLevel.Warning, "Escritura a offset no modelado 0x{0:X} = 0x{1:X}", offset, value);
        }

        private uint ReadPins()
        {
            uint inputs = 0;
            for(var i = 0; i < PinCount; i++)
            {
                if(State[i])
                {
                    inputs |= 1u << i;
                }
            }
            // Pin de salida: se lee lo que se está sacando. Pin de entrada: el nivel externo.
            var level = (pdor & pddr) | (inputs & ~pddr);
            return level & ~pidr;
        }

        private void SetOutputs(uint value)
        {
            var oldOutputs = pdor & pddr;
            pdor = value;
            var newOutputs = pdor & pddr;
            for(var i = 0; i < PinCount; i++)
            {
                var bit = 1u << i;
                if((pddr & bit) != 0 && ((oldOutputs ^ newOutputs) & bit) != 0 || (pddr & bit) != 0 && !driven[i])
                {
                    Connections[i].Set((newOutputs & bit) != 0);
                    driven[i] = true;
                }
                else if((pddr & bit) == 0)
                {
                    driven[i] = false;
                }
            }
        }

        private void WriteIcr(int pin, uint value)
        {
            // ISF (bit 24) se borra escribiendo 1; el resto es configuración.
            var flag = icr[pin] & ICR_ISF;
            if((value & ICR_ISF) != 0)
            {
                flag = 0;
            }
            icr[pin] = (value & ICR_CONFIG_MASK) | flag;
            // Interrupción por nivel ya presente: queda pendiente de inmediato.
            EvaluatePinInterrupt(pin, State[pin], State[pin]);
            UpdateInterrupts();
        }

        private void GlobalInterruptControl(int firstPin, uint value)
        {
            var enables = value & 0xFFFF;
            var data = value >> 16;
            for(var i = 0; i < 16; i++)
            {
                if(((enables >> i) & 1) != 0)
                {
                    var pin = firstPin + i;
                    icr[pin] = (icr[pin] & 0xFFFF0000u) | data;
                }
            }
        }

        private void ClearFlags(int line, uint mask)
        {
            for(var i = 0; i < PinCount; i++)
            {
                if(((mask >> i) & 1) != 0 && Line(i) == line)
                {
                    icr[i] &= ~ICR_ISF;
                    // Si es por nivel y el nivel sigue activo, el flag vuelve a subir.
                    EvaluatePinInterrupt(i, State[i], State[i]);
                }
            }
            UpdateInterrupts();
        }

        private void EvaluatePinInterrupt(int pin, bool previous, bool current)
        {
            var irqc = (icr[pin] >> 16) & 0xF;
            var rising = !previous && current;
            var falling = previous && !current;
            bool trigger;
            switch(irqc)
            {
            case 1: case 9: trigger = rising; break;               // flanco de subida
            case 2: case 10: trigger = falling; break;             // flanco de bajada
            case 3: case 11: trigger = rising || falling; break;   // ambos flancos
            case 8: trigger = !current; break;                     // nivel bajo
            case 12: trigger = current; break;                     // nivel alto
            default: trigger = false; break;
            }
            if(trigger)
            {
                icr[pin] |= ICR_ISF;
            }
        }

        private uint InterruptFlags(int line)
        {
            uint flags = 0;
            for(var i = 0; i < PinCount; i++)
            {
                if((icr[i] & ICR_ISF) != 0 && Line(i) == line)
                {
                    flags |= 1u << i;
                }
            }
            return flags;
        }

        private int Line(int pin)
        {
            return (int)((icr[pin] >> 27) & 1);
        }

        private void UpdateInterrupts()
        {
            var line0 = false;
            var line1 = false;
            for(var i = 0; i < PinCount; i++)
            {
                var irqc = (icr[i] >> 16) & 0xF;
                var isInterrupt = irqc >= 8 && irqc <= 12;
                if(isInterrupt && (icr[i] & ICR_ISF) != 0)
                {
                    if(Line(i) == 0) { line0 = true; } else { line1 = true; }
                }
            }
            IRQ0.Set(line0);
            IRQ1.Set(line1);
        }

        private uint pdor;
        private uint pddr;
        private uint pidr;
        private uint lockReg;
        private uint pcns, icns, pcnp, icnp;
        private readonly uint[] icr;
        private readonly bool[] driven = new bool[PinCount];

        private const int PinCount = 32;
        private const uint ICR_ISF = 1u << 24;
        private const uint ICR_CONFIG_MASK = 0x080F0000u; // IRQS (27) + IRQC (19:16)

        private const long VERID = 0x00;
        private const long PARAM = 0x04;
        private const long LOCK = 0x0C;
        private const long PCNS = 0x10;
        private const long ICNS = 0x14;
        private const long PCNP = 0x18;
        private const long ICNP = 0x1C;
        private const long PDOR = 0x40;
        private const long PSOR = 0x44;
        private const long PCOR = 0x48;
        private const long PTOR = 0x4C;
        private const long PDIR = 0x50;
        private const long PDDR = 0x54;
        private const long PIDR = 0x58;
        private const long PDR_START = 0x60;
        private const long ICR_START = 0x80;
        private const long GICLR = 0x100;
        private const long GICHR = 0x104;
        private const long ISFR0 = 0x120;
        private const long ISFR1 = 0x124;
    }
}

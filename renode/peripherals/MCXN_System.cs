//
// Stubs de sistema de la MCXN947 para Renode.
//
// No simulan relojes ni consumo: solo guardan lo que escribe el firmware y
// devuelven los bits de "listo" que el SDK espera en sus lazos de espera,
// para que CLOCK_* y RESET_* del SDK terminen igual que en la placa.
//
//   MCXN_SYSCON         SYSCON0: PRESETCTRLx / AHBCLKCTRLx con sus alias SET/CLR,
//                       y control de acceso: tocar un periférico sin reloj AHB o
//                       en reset da BusFault (ver Gate() y GatingMode).
//   MCXN_SCG            SCG0: osciladores siempre válidos, CSR.SCS sigue a RCCR.SCS.
//   MCXN_FlexcommSelect Registros comunes de un LP_FLEXCOMM (ISTAT, PSELID, PID).
//
using System;
using System.Collections.Generic;
using System.Linq;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.Bus.Wrappers;

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    /// <summary>Banco de registros de 32 bits que recuerda lo escrito.</summary>
    public abstract class MCXN_RegisterStore : IDoubleWordPeripheral, IKnownSize
    {
        public virtual long Size => 0x1000;

        public virtual void Reset()
        {
            registers.Clear();
        }

        public virtual uint ReadDoubleWord(long offset)
        {
            return Get(offset);
        }

        public virtual void WriteDoubleWord(long offset, uint value)
        {
            registers[offset] = value;
        }

        protected uint Get(long offset)
        {
            return registers.TryGetValue(offset, out var value) ? value : 0u;
        }

        protected readonly Dictionary<long, uint> registers = new Dictionary<long, uint>();
    }

    /// <summary>Qué hacer cuando la CPU toca un periférico sin reloj o en reset.</summary>
    public enum MCXN_GatingMode
    {
        Fault,  // error en el log y BusFault; el acceso no llega al periférico
        Warn,   // error en el log, pero el acceso se hace
        Off,    // sin control
    }

    [AllowedTranslations(AllowedTranslation.ByteToDoubleWord | AllowedTranslation.WordToDoubleWord)]
    public class MCXN_SYSCON : MCXN_RegisterStore
    {
        public MCXN_SYSCON()
        {
            Reset();
        }

        public override void Reset()
        {
            base.Reset();
            // Valores tras reset según el SVD de NXP: ROM, FMU y FMC con reloj;
            // los demás periféricos sin reloj y ninguno retenido en reset.
            registers[AHBCLKCTRL0] = 0x603;
            GatedAccessCount = 0;
            LastGatedAccess = "";
        }

        /// <summary>
        /// Asocia un periférico a su bit de AHBCLKCTRLn (y PRESETCTRLn, que usa el
        /// mismo número de bit). Se llama desde la sección init: del .repl.
        /// hasReset = false para bloques sin bit en PRESETCTRLn.
        /// </summary>
        public void Gate(IBusPeripheral peripheral, int register, int bit, bool hasReset = true)
        {
            if(register < 0 || register > 3 || bit < 0 || bit > 31)
            {
                throw new RecoverableException($"AHBCLKCTRL{register}[{bit}] no existe");
            }
            gates[peripheral] = new MCXN_ClockGate(this, peripheral, register, bit, hasReset);
            ((SystemBus)this.GetMachine().SystemBus).EnablePeripheralAccessWrappers(peripheral,
                typeof(MCXN_GatedRead<>), typeof(MCXN_GatedWrite<>), silent: true);
        }

        public MCXN_GatingMode GatingMode { get; set; }

        /// <summary>Accesos sin reloj o en reset desde el último reset; un firmware sano deja 0.</summary>
        public int GatedAccessCount { get; private set; }

        /// <summary>Descripción del último de esos accesos.</summary>
        public string LastGatedAccess { get; private set; }

        internal MCXN_ClockGate GetGate(IBusPeripheral peripheral)
        {
            return gates[peripheral];
        }

        internal void ReportGatedAccess(IBusPeripheral peripheral, string description)
        {
            GatedAccessCount++;
            LastGatedAccess = this.GetMachine().SystemBus.DecorateWithCPUNameAndPC(description);
            peripheral.Log(LogLevel.Error, "{0}", LastGatedAccess);
        }

        public override void WriteDoubleWord(long offset, uint value)
        {
            // PRESETCTRLSET[n] 0x120, PRESETCTRLCLR[n] 0x140 -> PRESETCTRLn 0x100
            // AHBCLKCTRLSET[n] 0x220, AHBCLKCTRLCLR[n] 0x240 -> AHBCLKCTRLn 0x200
            if(InRange(offset, 0x120) || InRange(offset, 0x220))
            {
                registers[offset - 0x20] = Get(offset - 0x20) | value;
                return;
            }
            if(InRange(offset, 0x140) || InRange(offset, 0x240))
            {
                registers[offset - 0x40] = Get(offset - 0x40) & ~value;
                return;
            }
            base.WriteDoubleWord(offset, value);
        }

        public override uint ReadDoubleWord(long offset)
        {
            if(InRange(offset, 0x120) || InRange(offset, 0x140) || InRange(offset, 0x220) || InRange(offset, 0x240))
            {
                return 0; // alias de solo escritura
            }
            return base.ReadDoubleWord(offset);
        }

        /// <summary>true si el reloj AHB del bit indicado está habilitado (AHBCLKCTRLn).</summary>
        public bool IsClockEnabled(int register, int bit)
        {
            return ((Get(AHBCLKCTRL0 + 4 * register) >> bit) & 1) != 0;
        }

        /// <summary>true si el periférico del bit indicado está retenido en reset (PRESETCTRLn).</summary>
        public bool IsInReset(int register, int bit)
        {
            return ((Get(PRESETCTRL0 + 4 * register) >> bit) & 1) != 0;
        }

        private static bool InRange(long offset, long start)
        {
            return offset >= start && offset < start + 0x10;
        }

        private readonly Dictionary<IBusPeripheral, MCXN_ClockGate> gates = new Dictionary<IBusPeripheral, MCXN_ClockGate>();

        private const long PRESETCTRL0 = 0x100;
        private const long AHBCLKCTRL0 = 0x200;
    }

    /// <summary>Reloj AHB y reset de un periférico; decide si un acceso puede pasar.</summary>
    public class MCXN_ClockGate
    {
        public MCXN_ClockGate(MCXN_SYSCON syscon, IBusPeripheral peripheral, int register, int bit, bool hasReset)
        {
            this.syscon = syscon;
            this.peripheral = peripheral;
            this.register = register;
            this.bit = bit;
            this.hasReset = hasReset;
        }

        /// <summary>Vuelve si el acceso procede; si no, lanza la excepción que Renode convierte en BusFault.</summary>
        public void Check(string operation, long offset)
        {
            if(syscon.GatingMode == MCXN_GatingMode.Off)
            {
                return;
            }
            var clocked = syscon.IsClockEnabled(register, bit);
            var inReset = hasReset && syscon.IsInReset(register, bit);
            if(clocked && !inReset)
            {
                return;
            }
            // Solo se vigila al firmware: el monitor y los tests pueden mirar siempre.
            var bus = syscon.GetMachine().SystemBus;
            if(!bus.TryGetCurrentCPU(out var cpu))
            {
                return;
            }

            var cause = !clocked
                ? $"sin reloj (falta CLOCK_EnableClock: AHBCLKCTRL{register}[{bit}]=0)"
                : $"en reset (falta RESET_ReleasePeripheralReset: PRESETCTRL{register}[{bit}]=1)";
            syscon.ReportGatedAccess(peripheral, $"{operation} en {peripheral.GetName()}+0x{offset:X}, desde {bus.FindSymbolAt(cpu.PC.RawValue)}: {cause}");

            if(syscon.GatingMode == MCXN_GatingMode.Fault)
            {
                throw new BusAccessException(BusAccessError.GenericError);
            }
        }

        private readonly MCXN_SYSCON syscon;
        private readonly IBusPeripheral peripheral;
        private readonly int register;
        private readonly int bit;
        private readonly bool hasReset;
    }

    // Envoltorios de acceso al bus: valen para cualquier modelo, propio o de Renode.
    public class MCXN_GatedRead<T> : ReadHookWrapper<T>
    {
        public MCXN_GatedRead(PeripheralAccessMethods pam, Func<long, T> originalMethod) : base(pam, originalMethod)
        {
            gate = MCXN_GateLookup.Find(Peripheral);
        }

        public override T Read(long offset)
        {
            gate.Check("Lectura", offset);
            return OriginalMethod(offset);
        }

        private readonly MCXN_ClockGate gate;
    }

    public class MCXN_GatedWrite<T> : WriteHookWrapper<T>
    {
        public MCXN_GatedWrite(PeripheralAccessMethods pam, Action<long, T> originalMethod) : base(pam, originalMethod)
        {
            gate = MCXN_GateLookup.Find(Peripheral);
        }

        public override void Write(long offset, T value)
        {
            gate.Check("Escritura", offset);
            OriginalMethod(offset, value);
        }

        private readonly MCXN_ClockGate gate;
    }

    internal static class MCXN_GateLookup
    {
        public static MCXN_ClockGate Find(IBusPeripheral peripheral)
        {
            return peripheral.GetMachine().GetPeripheralsOfType<MCXN_SYSCON>().First().GetGate(peripheral);
        }
    }

    [AllowedTranslations(AllowedTranslation.ByteToDoubleWord | AllowedTranslation.WordToDoubleWord)]
    public class MCXN_SCG : MCXN_RegisterStore
    {
        public override uint ReadDoubleWord(long offset)
        {
            var value = base.ReadDoubleWord(offset);
            switch(offset)
            {
            case 0x10: // CSR: la fuente activa es la que pidió RCCR
                return (value & ~SCS_MASK) | (Get(0x14) & SCS_MASK);
            case 0x100: // SOSCCSR
            case 0x200: // SIRCCSR
            case 0x300: // FIRCCSR
            case 0x400: // ROSCCSR
            case 0x500: // APLLCSR (LOCK)
            case 0x600: // SPLLCSR (LOCK)
                return value | VALID;
            case 0x800: // LDOCSR
                return value | VOUT_OK;
            }
            return value;
        }

        private const uint SCS_MASK = 0x0F000000u;
        private const uint VALID = 1u << 24;
        private const uint VOUT_OK = 1u << 31;
    }

    /// <summary>
    /// Registros comunes de un LP_FLEXCOMM, en base+0xFF0 (ISTAT 0xFF4, PSELID 0xFF8, PID 0xFFC).
    /// Indica que LPUART, LPSPI y LPI2C están presentes y guarda la selección.
    /// </summary>
    public class MCXN_FlexcommSelect : IDoubleWordPeripheral, IKnownSize
    {
        public long Size => 0x10;

        public void Reset()
        {
            pselid = 0;
        }

        public uint ReadDoubleWord(long offset)
        {
            switch(offset)
            {
            case 0x4: return 0;                                // ISTAT
            case 0x8: return PRESENT | (pselid & 0xF);         // PSELID
            case 0xC: return 0x00000000;                       // PID
            }
            return 0;
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            if(offset != 0x8)
            {
                return;
            }
            if((pselid & LOCK) != 0 && (value & 0x7) != (pselid & 0x7))
            {
                this.Log(LogLevel.Warning, "PSELID bloqueado, se ignora el cambio de periférico");
                return;
            }
            pselid = value & 0xF;
            this.Log(LogLevel.Debug, "Periférico seleccionado: {0}", Name(pselid & 0x7));
        }

        /// <summary>Periférico elegido por el firmware: none, uart, spi, i2c o uart+i2c.</summary>
        public string Selected => Name(pselid & 0x7);

        private static string Name(uint persel)
        {
            switch(persel)
            {
            case 1: return "uart";
            case 2: return "spi";
            case 3: return "i2c";
            case 7: return "uart+i2c";
            default: return "none";
            }
        }

        private uint pselid;
        private const uint LOCK = 0x8;
        private const uint PRESENT = 0x70; // UARTPRESENT | SPIPRESENT | I2CPRESENT
    }
}

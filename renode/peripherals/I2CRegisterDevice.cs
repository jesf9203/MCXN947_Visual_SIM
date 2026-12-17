//
// Dispositivo I2C genérico para pruebas SIL: un mapa de 256 registros de
// 8 bits con puntero, como la mayoría de sensores, EEPROM pequeñas o
// expansores de E/S.
//
//   Escritura [reg, d0, d1, ...]  -> puntero = reg; d0 en reg, d1 en reg+1, ...
//   Escritura [reg] + Lectura N   -> devuelve reg, reg+1, ... (repeated start)
//   Lectura N sin escribir antes  -> sigue desde el puntero actual
//
// Se conecta en el .repl a un controlador LPI2C:
//   sensor: I2C.I2CRegisterDevice @ lpi2c2 0x48
//
// Desde el monitor o un test:
//   lpi2c2.sensor SetRegister 0x00 0x19
//   lpi2c2.sensor SetRegister16 0x00 0x1940       (big-endian por defecto)
//   lpi2c2.sensor GetRegister 0x01
//   lpi2c2.sensor WriteCount                      escrituras recibidas
//
using System.Collections.Generic;
using System.Linq;
using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;

namespace Antmicro.Renode.Peripherals.I2C
{
    public class I2CRegisterDevice : II2CPeripheral
    {
        public I2CRegisterDevice(IMachine machine)
        {
            Reset();
        }

        public void Reset()
        {
            registers = new byte[256];
            pointer = 0;
            pointerSetInTransaction = false;
            WriteCount = 0;
            ReadCount = 0;
        }

        public int WriteCount { get; private set; }
        public int ReadCount { get; private set; }

        public void SetRegister(byte register, byte value)
        {
            registers[register] = value;
        }

        public byte GetRegister(byte register)
        {
            return registers[register];
        }

        public void SetRegister16(byte register, ushort value, bool bigEndian = true)
        {
            var first = (byte)(bigEndian ? value >> 8 : value);
            var second = (byte)(bigEndian ? value : value >> 8);
            registers[register] = first;
            registers[(byte)(register + 1)] = second;
        }

        public void Write(byte[] data)
        {
            if(data.Length == 0)
            {
                return;
            }
            var index = 0;
            if(!pointerSetInTransaction)
            {
                pointer = data[0];
                pointerSetInTransaction = true;
                index = 1;
            }
            for(; index < data.Length; index++)
            {
                registers[pointer] = data[index];
                this.Log(LogLevel.Debug, "Escritura reg 0x{0:X2} = 0x{1:X2}", pointer, data[index]);
                pointer++;
                WriteCount++;
            }
        }

        public byte[] Read(int count = 1)
        {
            var result = new List<byte>(count);
            for(var i = 0; i < count; i++)
            {
                result.Add(registers[pointer]);
                pointer++;
            }
            ReadCount += count;
            this.Log(LogLevel.Debug, "Lectura de {0} byte(s): {1}", count, string.Join(" ", result.Select(b => b.ToString("X2"))));
            return result.ToArray();
        }

        public void FinishTransmission()
        {
            // Una nueva transacción empieza fijando el puntero otra vez.
            pointerSetInTransaction = false;
        }

        private byte[] registers;
        private byte pointer;
        private bool pointerSetInTransaction;
    }
}

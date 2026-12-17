# MCXN947_Visual_SIM

Simulador de la tarjeta **FRDM-MCXN947** sobre [Renode](https://renode.io). Corre
**el mismo `.elf`** que se programa en la placa, sin hardware, y permite probarlo
con tests automáticos (Robot Framework). No depende de un firmware en particular:
cada proyecto le pasa su `.elf`.

Incluye un **panel web** con la placa dibujada para verla y manejarla en vivo.

```
renode/
  frdm_mcxn947.resc            script de arranque: carga modelos, plataforma y ELF
  debug.resc                   igual, con servidor GDB en el puerto 3333
  stop_debug.ps1               cierra el Renode de una sesión de depuración
  platforms/mcxn947.repl       el MCU: núcleo, memoria, GPIO, LP_FLEXCOMM, ADC, TSI
  platforms/frdm_mcxn947.repl  la placa: LED RGB, SW2, SW3
  peripherals/*.cs             modelos propios de periféricos de la MCXN947
  robot/frdm_mcxn947.resource  palabras clave de Robot para los tests
panel/                         panel web (panel.py y la página en web/)
tests/                         tests de los modelos (.robot) y del panel, con el firmware de referencia
scripts/                       run_tests.ps1 (Windows) y package.sh (releases)
```

## Qué está modelado

| Bloque | Modelo | Estado |
|---|---|---|
| Cortex-M33 + NVIC + SysTick (48 MHz) | Renode (`CortexM`, `NVIC`) | completo, sin TrustZone |
| Flash 2 MB, SRAMX, SRAM 416 KB | Renode (`MappedMemory`) | completo |
| GPIO0-5 (RGPIO) | `MCXN_GPIO.cs` | salidas, entradas, interrupciones por nivel/flanco (IRQ0/IRQ1) |
| PORT0-5 | memoria | guarda lo escrito (mux, pulls); no afecta a la simulación |
| LPUART0-9 | Renode `NXP_LPUART` | TX/RX con FIFO; consola en **LPUART4** |
| LPI2C0-9 (maestro) | `MCXN_LPI2C.cs` | copia corregida del modelo de Renode (ver abajo) |
| LP_FLEXCOMM0-9 (PSELID) | `MCXN_System.cs` | selección UART/SPI/I2C; IRQ compartida |
| ADC0-1 (LPADC) | `MCXN_LPADC.cs` | triggers por SW, comandos con LOOP/NEXT, 2 FIFOs, IRQs, 12 y 16 bits |
| TSI0 (touch) | `MCXN_TSI.cs` | self-cap por disparo SW, umbrales, IRQ fin de escaneo |
| SYSCON, SCG | `MCXN_System.cs` | stubs: los lazos de espera de `CLOCK_*` / `RESET_*` del SDK terminan |
| Relojes AHB y resets de periféricos | `MCXN_System.cs` | tocar un periférico sin reloj o en reset da BusFault (ver abajo) |
| SPC, VBAT, VREF, ITRC, GDET, CMC, FMU | sin modelo | leen 0, ignoran escrituras (aparecen en el log) |

**No** se modela: core 1, LPSPI, DMA, disparos por hardware del ADC, CTIMER/PWM,
USB, Ethernet, FlexIO/LCD, NPU, consumo ni tiempos reales de los periféricos (una
conversión ADC o una transferencia I2C terminan en el acto). El reloj del núcleo
es fijo: cambiar la frecuencia en `board.c` no cambia la del SysTick simulado
(`systickFrequency` en `mcxn947.repl`).

Tampoco se simula la boot ROM (CMPA/CFPA, ISP, validación de la imagen): la
simulación empieza en `Reset_Handler`, con la RAM en cero.

### Periféricos sin reloj o en reset

Si el firmware toca un periférico sin haber llamado a `CLOCK_EnableClock()`, o
mientras está en reset, el modelo escribe un error en el log y genera un
**BusFault** (HardFault si no está habilitado), con `CFSR` y `BFAR` correctos:

```
[ERROR] gpio0: [cpu: 0x6A8] Lectura en frdm_mcxn947.gpio0+0x50, desde GPIO_PinRead: sin reloj (falta CLOCK_EnableClock: AHBCLKCTRL0[19]=0)
```

```
syscon GatedAccessCount              accesos indebidos desde el reset (debe ser 0)
syscon LastGatedAccess               descripción del último
syscon GatingMode Warn               Fault (por defecto) | Warn (solo avisa) | Off
```

Cada periférico se asocia a su bit en la sección `init:` de `syscon`, en
`mcxn947.repl`. **Al agregar un periférico al modelo, agrega su línea `Gate`**;
sin ella, no se vigila. Los bits salen de `kCLOCK_*` (`fsl_clock.h`) y
`k*_RST_SHIFT_RSTn` (`fsl_reset.h`).

Límites:

- El estado tras reset es el del SVD de NXP: sin reloj y fuera de reset. Por eso,
  olvidar `RESET_ReleasePeripheralReset()` al arrancar no se detecta; sí se
  detecta usar un periférico que el firmware dejó en reset.
- No se vigila el reloj *funcional* (`CLOCK_AttachClk()`, `CLOCK_SetClkDiv()`).
- Poner un periférico en reset bloquea el acceso, pero no borra sus registros.
- GPIO5 y PORT5 no tienen bit en SYSCON, y los bloques sin modelo (SPC, VREF...)
  no se vigilan.

### Arreglo en el LPI2C

El modelo `S32K3XX_LowPowerInterIntegratedCircuit` de Renode 1.17.1 calcula
`MRDR.RXEMPTY` *después* de sacar el byte de la FIFO; al leer el último byte el
registro dice "vacío" y `LPI2C_MasterReceive()` del SDK se queda colgado.
`MCXN_LPI2C.cs` es una copia (licencia MIT, `LICENSE-renode-infrastructure.txt`)
con ese único cambio.

## Instalación (una vez)

Probado con Renode 1.17.1 portable en Windows 11:

1. Descarga `renode-1.17.1.windows-portable.zip` de
   https://github.com/renode/renode/releases y descomprímelo en `..\tools\renode`
   (junto al repo: `D:\MCU\tools\renode`).
2. Crea el entorno de Python para los tests (Python 3.12; el 3.14 no tiene
   ruedas para algunas dependencias fijadas por Renode):

   ```powershell
   & "$env:USERPROFILE\.mcuxpressotools\python-3.12\python.exe" -m venv ..\tools\renode-venv
   ..\tools\renode-venv\Scripts\python -m pip install -r ..\tools\renode\tests\requirements.txt
   ```

Si los pones en otro sitio, define `RENODE_DIR` y `RENODE_VENV`.

## Panel web

```powershell
python panel/panel.py ruta/al/firmware.elf
```

Arranca Renode, abre `http://localhost:8947` en el navegador y se cierra con Ctrl+C.
Usa solo la biblioteca estándar de Python (3.9 o posterior); no necesita el venv. En
VS Code: tareas *Panel: aplicación* y *Panel: periph_demo*.

| En la página | En la placa |
|---|---|
| LED RGB | P0_10 (rojo), P0_27 (verde), P1_2 (azul) |
| SW2, SW3 | Presionados mientras se mantienen, con el ratón o con espacio/Enter |
| TOUCH | Touch pad, TSI0 canal 3 |
| Deslizador ADC0_A2 | Tensión en el canal 2 del ADC0, de 0 a 3.3 V |
| Consola | LPUART4 (la VCOM del MCU-Link) |
| RESET | Reinicia el MCU; el ADC conserva su tensión |

También avisa si el firmware accede a un periférico sin reloj o en reset.

- El estado de los LEDs se consulta unas 50 veces por segundo: un pulso más corto que
  20 ms puede no verse. Para comprobar tiempos, usa los tests de Robot.
- El dibujo es esquemático: no respeta las posiciones reales de los componentes.
- Solo acepta conexiones de este equipo. Con `--port` se pueden abrir varios a la vez.
- Busca Renode en `--renode`, en `RENODE_DIR` o en `tools/renode` junto al repo.

## Uso sin panel

Simular cualquier `.elf` de la FRDM-MCXN947, desde la raíz de este repo:

```powershell
..\tools\renode\renode.exe -e '$bin=@ruta/al/firmware.elf; include @renode/frdm_mcxn947.resc; start'
```

Se abre el monitor y una ventana con la consola LPUART4. Comandos útiles en el
monitor:

```
gpio0.led_red State                  estado de un LED
gpio0.sw2 Press / Release / PressAndRelease
tsi0 Touch 3 true                    dedo sobre el touch pad (canal 3)
adc0 SetChannelVoltage 2 1.65        tensión en ADC0_A2
machine LoadPlatformDescriptionFromString "sensor: I2C.I2CRegisterDevice @ lpi2c2 0x48"
lpi2c2.sensor SetRegister 0x00 0x19  registro del dispositivo I2C simulado
sysbus FindSymbolAt `cpu PC`         en qué función está el firmware
pause / start / emulation RunFor "0.5"
```

Para depurar, usa `renode/debug.resc` en lugar de `frdm_mcxn947.resc` y conecta
`arm-none-eabi-gdb firmware.elf` con `target remote :3333`. La simulación espera
en el reset hasta que GDB se conecta.

## Tests del simulador

Los modelos se prueban con
[frdm_mcxn947_baremetal](https://github.com/jesf9203/frdm_mcxn947_baremetal) como
firmware de referencia. Clónalo junto a este repo, compílalo
(`cmake --build --preset debug`) y corre:

```powershell
.\scripts\run_tests.ps1               # todas las suites
.\scripts\run_tests.ps1 periph_demo   # solo una
.\scripts\run_tests.ps1 panel         # solo el panel web
```

Reporte en `build\renode-results\report.html`. El CI compila la versión fijada en
`FIRMWARE_REF` (`.github/workflows/ci.yml`).

## Tests de un proyecto de firmware

Importa las palabras clave de `renode/robot/frdm_mcxn947.resource` y define la
variable de entorno `SIM_ELF_DIR` con la carpeta de los `.elf`:

```robot
*** Settings ***
Resource            <ruta al simulador>/renode/robot/frdm_mcxn947.resource
Test Setup          Crear Placa    ${BUILD_DIR}${/}mi_firmware.elf
Test Teardown       Terminar Prueba                      # falla si hubo accesos sin reloj

*** Test Cases ***
Mi Prueba
    Execute Command    adc0 SetChannelVoltage 2 1.0      # estímulo
    Conectar Consola
    Start Emulation
    Wait For Line On Uart    ready
    Comando    adc 2    adc ch=2 raw=1241 mv=1000        # comando y respuesta esperada
```

Otras palabras clave de Renode: `Create LED Tester` / `Assert LED State`,
`Create Terminal Tester` / `Wait For Line On Uart`, `Execute Command` (cualquier
comando del monitor). Ver
https://renode.readthedocs.io/en/latest/introduction/testing.html

## Versiones y ramas

Versionado automático con semantic-release a partir del título de los PRs
(Conventional Commits): `feat:` sube la minor; `fix:`, `perf:`, `refactor:` y
`revert:` la patch; `feat!:` la major; el resto no genera release.

| PR | Tipo de merge | Release |
|---|---|---|
| `feature/*` → `developer` | Squash and merge | pre-release `vX.Y.Z-dev.N` |
| `developer` → `main` | Create a merge commit | estable `vX.Y.Z` |
| `main` → `developer` (tras cada release estable) | Create a merge commit | — |

`main` y `developer` están protegidas: solo aceptan PRs con el check
`Renode tests (SIL)` en verde. Cada release incluye el simulador empaquetado
(`mcxn947-visual-sim-vX.Y.Z.tar.gz`).

## Licencias de terceros

`renode/peripherals/MCXN_LPI2C.cs` deriva de renode-infrastructure (Antmicro,
licencia MIT): ver `renode/peripherals/LICENSE-renode-infrastructure.txt`.

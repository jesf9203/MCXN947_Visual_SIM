*** Settings ***
Documentation       GPIO, UART, I2C y ADC con el firmware de prueba examples/periph_demo,
...                 manejado por la consola (LPUART4) como lo haría un técnico en la placa.
Resource            ../renode/robot/frdm_mcxn947.resource
Test Setup          Preparar
Test Teardown       Terminar Prueba
Suite Teardown      Reset Emulation

*** Variables ***
${SENSOR_ADDR}      0x48
${ADC_CHANNEL}      2

*** Keywords ***
Preparar
    Crear Placa    ${BUILD_DIR}${/}periph_demo.elf
    # Dispositivo I2C de prueba en el bus del header Arduino.
    Execute Command    machine LoadPlatformDescriptionFromString "sensor: I2C.I2CRegisterDevice @ lpi2c2 ${SENSOR_ADDR}"
    Conectar Consola
    Start Emulation
    Wait For Line On Uart    ready

*** Test Cases ***
# --------------------------------------------------------------------- UART
Responde Por La Consola
    Comando    ping    pong

Informa La Version
    Comando    ver    frdm_mcxn947_baremetal v

Rechaza Comandos Desconocidos
    Comando    hola    err comando desconocido: hola

# --------------------------------------------------------------------- GPIO
Enciende Y Apaga Los LEDs
    ${red}=     Create LED Tester    sysbus.gpio0.led_red    defaultTimeout=0.5
    ${blue}=    Create LED Tester    sysbus.gpio1.led_blue   defaultTimeout=0.5

    Comando    led r 1    ok
    Assert LED State    true     testerId=${red}
    Assert LED State    false    testerId=${blue}

    Comando    led b 1    ok
    Assert LED State    true     testerId=${blue}

    Comando    led r 0    ok
    Assert LED State    false    testerId=${red}

Lee El Nivel De Los Botones
    Comando    btn    sw2=0 sw3=0
    Execute Command    gpio0.sw2 Press
    Comando    btn    sw2=1 sw3=0
    Execute Command    gpio0.sw3 Press
    Comando    btn    sw2=1 sw3=1
    Execute Command    gpio0.sw2 Release
    Execute Command    gpio0.sw3 Release
    Comando    btn    sw2=0 sw3=0

Avisa Al Presionar Un Boton Por Interrupcion
    Execute Command    gpio0.sw2 PressAndRelease
    Wait For Line On Uart    evt sw2
    Execute Command    gpio0.sw3 PressAndRelease
    Wait For Line On Uart    evt sw3

# ---------------------------------------------------------------------- ADC
Mide La Tension De Un Canal
    Execute Command    adc0 SetChannelVoltage ${ADC_CHANNEL} 1.65
    Comando    adc ${ADC_CHANNEL}    adc ch=2 raw=2048 mv=1650

Mide Los Extremos De La Escala
    Execute Command    adc0 SetChannelVoltage ${ADC_CHANNEL} 0
    Comando    adc ${ADC_CHANNEL}    adc ch=2 raw=0 mv=0
    Execute Command    adc0 SetChannelVoltage ${ADC_CHANNEL} 3.3
    Comando    adc ${ADC_CHANNEL}    adc ch=2 raw=4095 mv=3300

Cada Canal Tiene Su Propio Valor
    Execute Command    adc0 SetChannelVoltage 0 0.825
    Execute Command    adc0 SetChannelVoltage ${ADC_CHANNEL} 2.475
    Comando    adc 0    adc ch=0 raw=1024 mv=825
    Comando    adc ${ADC_CHANNEL}    adc ch=2 raw=3072 mv=2476

# ---------------------------------------------------------------------- I2C
Lee Registros De Un Dispositivo I2C
    Execute Command    lpi2c2.sensor SetRegister16 0x00 0x1940
    Execute Command    lpi2c2.sensor SetRegister 0x02 0x7F
    Comando    i2c r ${SENSOR_ADDR} 0x00 3    i2c 19 40 7f

Escribe Registros De Un Dispositivo I2C
    Comando    i2c w ${SENSOR_ADDR} 0x10 0xaa 0x55    ok
    ${r10}=    Execute Command    lpi2c2.sensor GetRegister 0x10
    ${r11}=    Execute Command    lpi2c2.sensor GetRegister 0x11
    Should Be Equal As Integers    ${r10}    0xAA
    Should Be Equal As Integers    ${r11}    0x55
    Comando    i2c r ${SENSOR_ADDR} 0x10 2    i2c aa 55

Detecta Un Dispositivo I2C Ausente
    Comando    i2c r 0x50 0x00 1    err i2c nack

*** Settings ***
Documentation       El modelo detecta accesos a periféricos sin reloj AHB o en reset
...                 (MCXN_SYSCON.Gate). Se usa periph_demo y se le quita el reloj o se
...                 pone en reset el GPIO0 desde el monitor, como si faltara
...                 CLOCK_EnableClock() o RESET_ReleasePeripheralReset().
Resource            ../renode/robot/frdm_mcxn947.resource
Test Setup          Crear Placa    ${BUILD_DIR}${/}periph_demo.elf
Suite Teardown      Reset Emulation

*** Variables ***
${GPIO0_BIT}        0x80000    # bit 19 de AHBCLKCTRL0 y PRESETCTRL0
${PRESETCTRLSET0}   0x120
${AHBCLKCTRLCLR0}   0x240
${CFSR}             0xE000ED28
${BFAR}             0xE000ED38

*** Keywords ***
Arrancar
    Conectar Consola
    Start Emulation
    Wait For Line On Uart    ready

Reloj De GPIO0 Debe Ser
    [Arguments]    ${esperado}
    ${on}=    Execute Command    syscon IsClockEnabled 0 19
    Should Be Equal As Strings    ${on.strip()}    ${esperado}

Debe Haber BusFault En GPIO0
    [Arguments]    ${causa}
    Wait Until Keyword Succeeds    2s    50ms    Debe Haber Accesos Indebidos
    ${ultimo}=    Execute Command    syscon LastGatedAccess
    Should Contain    ${ultimo}    gpio0
    Should Contain    ${ultimo}    ${causa}
    # PRECISERR + BFARVALID, y la dirección dentro de GPIO0.
    ${cfsr}=    Execute Command    sysbus ReadDoubleWord ${CFSR}
    Should Be Equal As Integers    ${cfsr}    0x8200
    ${bfar}=    Execute Command    sysbus ReadDoubleWord ${BFAR}
    ${base}=    Evaluate    int('''${bfar}''', 0) & ~0xFFF
    Should Be Equal As Integers    ${base}    0x40096000

Debe Haber Accesos Indebidos
    ${n}=    Execute Command    syscon GatedAccessCount
    Should Not Be Equal As Integers    ${n}    0

*** Test Cases ***
Los Perifericos Salen Del Reset Sin Reloj
    Reloj De GPIO0 Debe Ser    False
    Arrancar
    Reloj De GPIO0 Debe Ser    True
    Comprobar Relojes
    Execute Command    pause
    Execute Command    machine Reset
    Reloj De GPIO0 Debe Ser    False

Acceder Sin Reloj Da BusFault
    Arrancar
    Execute Command    syscon WriteDoubleWord ${AHBCLKCTRLCLR0} ${GPIO0_BIT}
    Write Line To Uart    btn
    Debe Haber BusFault En GPIO0    CLOCK_EnableClock

Acceder En Reset Da BusFault
    Arrancar
    Execute Command    syscon WriteDoubleWord ${PRESETCTRLSET0} ${GPIO0_BIT}
    Write Line To Uart    btn
    Debe Haber BusFault En GPIO0    RESET_ReleasePeripheralReset

En Modo Warn Solo Avisa
    Execute Command    syscon GatingMode Warn
    Arrancar
    Execute Command    syscon WriteDoubleWord ${AHBCLKCTRLCLR0} ${GPIO0_BIT}
    Comando    btn    sw2=0 sw3=0
    Debe Haber Accesos Indebidos

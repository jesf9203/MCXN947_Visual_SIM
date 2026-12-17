*** Settings ***
Documentation       Firmware de referencia frdm_mcxn947_baremetal en la FRDM-MCXN947 simulada:
...                 secuencia de LEDs al arrancar y touch pad (TSI0 canal 3).
Resource            ../renode/robot/frdm_mcxn947.resource
Test Setup          Crear Placa    ${BUILD_DIR}${/}frdm_mcxn947_baremetal.elf
Test Teardown       Terminar Prueba
Suite Teardown      Reset Emulation

*** Variables ***
${TOUCH_CHANNEL}    3

*** Keywords ***
Pasar El Arranque
    [Documentation]    Corre 1 s simulado (LEDs de arranque + calibración del touch) y sigue en tiempo real.
    Execute Command    emulation RunFor "1"
    Start Emulation

*** Test Cases ***
Arranca Con La Secuencia Rojo Verde Azul
    ${red}=      Create LED Tester    sysbus.gpio0.led_red      defaultTimeout=1
    ${green}=    Create LED Tester    sysbus.gpio0.led_green    defaultTimeout=1
    ${blue}=     Create LED Tester    sysbus.gpio1.led_blue     defaultTimeout=1
    Start Emulation

    Assert LED State    true     testerId=${red}
    Assert LED State    false    testerId=${red}
    Assert LED State    true     testerId=${green}
    Assert LED State    false    testerId=${green}
    Assert LED State    true     testerId=${blue}
    Assert LED State    false    testerId=${blue}

Calibra El Touch Sin Parpadeo De Error
    ${red}=    Create LED Tester    sysbus.gpio0.led_red    defaultTimeout=1
    Pasar El Arranque

    # Si touch_init() fallara, el rojo parpadearía para siempre.
    Assert LED State    false    testerId=${red}    timeout=0.5
    ${out}=      Execute Command    tsi0 ScanCount
    ${scans}=    Evaluate    int('''${out}'''.strip(), 0)
    Should Be True    ${scans} >= 17    La calibración hace 17 escaneos y van ${scans}

Tocar El Pad Enciende El LED Azul
    ${blue}=    Create LED Tester    sysbus.gpio1.led_blue    defaultTimeout=1
    Pasar El Arranque
    Assert LED State    false    testerId=${blue}

    Execute Command    tsi0 Touch ${TOUCH_CHANNEL} true
    Assert LED State    true     testerId=${blue}

    Execute Command    tsi0 Touch ${TOUCH_CHANNEL} false
    Assert LED State    false    testerId=${blue}

Un Toque Debil No Cuenta Como Toque
    ${blue}=    Create LED Tester    sysbus.gpio1.led_blue    defaultTimeout=1
    Pasar El Arranque

    # Menos del umbral de TOUCH_THRESHOLD por encima de la línea base.
    Execute Command    tsi0 TouchDelta 20
    Execute Command    tsi0 Touch ${TOUCH_CHANNEL} true
    Assert LED State    false    testerId=${blue}    timeout=0.5

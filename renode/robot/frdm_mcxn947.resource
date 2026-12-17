*** Settings ***
Documentation       Palabras clave comunes para simular la FRDM-MCXN947 en Renode.
...                 Las usan los tests de este repo y los de cada proyecto de firmware.
...                 La variable de entorno SIM_ELF_DIR indica la carpeta de los .elf.

*** Variables ***
${RENODE_DIR}       ${CURDIR}${/}..
${BUILD_DIR}        %{SIM_ELF_DIR}
${CONSOLE}          sysbus.lpuart4

*** Keywords ***
Crear Placa
    [Documentation]    Crea la FRDM-MCXN947 simulada y carga el ELF indicado (sin arrancarla).
    [Arguments]    ${elf}
    File Should Exist Or Fail    ${elf}
    Execute Command    $bin=@${elf}
    Execute Script     ${RENODE_DIR}${/}frdm_mcxn947.resc

File Should Exist Or Fail
    [Arguments]    ${path}
    ${exists}=    Evaluate    os.path.isfile(r'''${path}''')    modules=os
    Should Be True    ${exists}    No existe ${path}: compila primero el firmware o revisa SIM_ELF_DIR

Comprobar Relojes
    [Documentation]    Falla si el firmware tocó algún periférico sin reloj o en reset.
    ...                Va en el Test Teardown de cada suite.
    ${n}=         Execute Command    syscon GatedAccessCount
    ${ultimo}=    Execute Command    syscon LastGatedAccess
    Should Be Equal As Integers    ${n}    0    ${ultimo}

Terminar Prueba
    [Documentation]    Teardown normal: revisa los relojes y limpia como Renode por defecto.
    Run Keyword If Test Passed    Comprobar Relojes
    Renode Test Teardown

Conectar Consola
    [Documentation]    Terminal sobre la VCOM (LPUART4) para leer y escribir líneas.
    Create Terminal Tester    ${CONSOLE}    timeout=2    defaultWaitForEcho=False

Comando
    [Documentation]    Envía un comando por la consola y espera la respuesta exacta.
    [Arguments]    ${comando}    ${respuesta}
    Write Line To Uart    ${comando}
    Wait For Line On Uart    content=${respuesta}

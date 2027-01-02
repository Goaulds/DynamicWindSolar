using System;
using Unity.Mathematics;

namespace DynamicWindSolar.Systems
{
    // Generated from NASA POWER monthly climatology (wind at 50 m, cloud amount). Exact values for the game's own climates,
    // plus a coarse world grid for custom maps. Each month holds strength (percent of the annual mean),
    // direction change (degrees clockwise from the annual mean, stored with an offset of 128)
    // and mean cloud cover (percent).
    internal static class WindClimateData
    {
        internal const int Months = 12;
        private const int BytesPerPoint = Months * 3;
        private const float KnownRadius = 1.5f;
        private const int GridRows = 14, GridColumns = 18;
        private const float FirstLatitude = -60f, LatitudeStep = 10f, FirstLongitude = -180f, LongitudeStep = 20f;

        private static readonly float2[] s_KnownPoints =
        {
            new float2(-27.3f, 153.46f) /* Brisbane */,
            new float2(62.04f, 28.51f) /* Finland-Savo */,
            new float2(-51.67f, -72.65f) /* Patagonia */,
            new float2(37.22f, 25.03f) /* Cyclades */,
            new float2(64.7f, -22.32f) /* Iceland */,
            new float2(35.2f, -101.89f) /* Texas-Amarillo */,
            new float2(31.54f, 121.39f) /* Shanghai */,
            new float2(57.23f, -4.55f) /* Scottish-Highlands */,
            new float2(47.26f, 11.41f) /* Innsbruck */,
            new float2(-43.9f, 171.74f) /* Canterbury-NZ */,
            new float2(38.75f, -108.07f) /* Colorado-Grand-Mesa */,
            new float2(37.77f, -122.42f) /* San-Francisco */,
            new float2(61.5f, 23.76f) /* Tampere */
        };

        private static readonly byte[] s_Data = Convert.FromBase64String(
            "ZGk2aH81Z4Q2YpYuXa4tZbwxYc0nY9ogZTUiZUcsZUYwZ1I2a3NOa2pNbZtJaJJMYo9KXZxIVnlHWX9GYoRIYYVTZ3FYbnVTc3tTaXxQZ4FRYY" +
            "BPV4pKW4RLWIdKXIpMXYNNaIBQcXpTcXtTcGtHcV9EZ2g7X3k1UXApV3wVa4YKbYkKXYcZX40uYIZAbH9JfpJUfY9Tc49SZ4pRVXBNR3JORFxQ" +
            "SV5OXZZRZ2lRdHNTfItSZK8uaKc0a5ovcostZ28sZWApWV8oVV8rXGEjZIQlaKQmZrEyYkVBZWJDaYBAabFBZrpGXrlPYtpGZa89YnM/YWU6Yl" +
            "Y5Zjw3e4BTcoBRbYFQX3tOV3dNUYRVT4ZWVYZUYoVQaXROb4BPc4FQe3RMc3VKboNIXpFGW7RLV8BIWLRDVKxBVZNCX2hEamZKd2xKZ9pEYdpA" +
            "YdpAYGU/ZHY+ZGs8YXc8YYBAaZJCaH1EZotGZ9pIWGw5ZoM+boo5eYw3b4Qyc4UjWoEzV4IxYXklY34oX3UvWWs8YNo6Z486ZoA6a4Q1boAzbn" +
            "0sZG44YXA5XXsuWo0sWqUyZb87am9UaGdPap1FZp5DY5o/X6hCWYFCW3pBY4JFYntQZmtXbXJUV4ZaX4JZaYNabH5bantcaXlca3xdaYdeaH9d" +
            "Zn1cWoBcV4dbWIFdYIBaaH1baH1baoBaZ4BaaX9baoNca39fZX5cXoVcVoFdWH5hYXtgZHpfaX5faoFeaYpcZYVcaX1faYJgZ4RgYIRgWXhhVn" +
            "lgX35fYnheaINeaIVeZYVcZYdebHlga4Zga4RgY4BgWnpgVXdcYIRaYoNaZ4JbZYZbZ3pcZodcanpdbItebIBfZXleWnpcV31dYIVcZIdcZH5d" +
            "ZYpbZXVeZnheaYBeaYRfbYJfZntdXH5dV4RcYn5bZIdaY4BcZYBaYnVdZ3ZeaoFea35ebYRdY4NcXYBbVoVgYn1hZn1gZ3VgZW9cY3pbZnVZa3" +
            "5Xa4Vbao5eYoteWoRfVn5gX4FgZX1gaINgaXVgZmtfaXlfanldaIVcZ4hfZZBgWYdfVXhgXHpfY31ga4RgaYBgaHxga3peaYBcZn5daYRfYoph" +
            "WYZgUYdhXIlfZIReb4RfbYFgbHxgbnVgan9eaHZeaINfXn9gUYRgVIleYZFdaItbbIFcaH1daH1db3pfbXZeaHZfZXtgW3xfU4BfVIteZY1caI" +
            "1caYZdZHReaGtfbHJfbXZeaHleZXpeXH9cWIlfVIVeZoJea4RdaXxeYnpdaW5eaXRcanpbaH1cZYBeXopeWJReU3deX4BeaXxdanteZ4pdZ4te" +
            "a3xebH1ea31dZX9eYIxeVoNfUYJfW35dbHxda4NdaYJfaINfbIxebIJgaXtfZ31eX39gVXhfU4ZeXoBcaYRba4NdaH5eaXlfaYBea4ZeaIBfaX" +
            "teXnlfV4ReVoZfYIJeaINeaoFeanpfanpga3xgaIdfaIFgaHxgXHpgVoxfYoRVYoRUYYRUaHtWZ35VanZWaHlVYIhVZ4JWZntVY4FVW4pVXoVX" +
            "Yn5YZX1baH1baoBaaIBaZXRaX4Fba4JcZ4FbYYdaWYFaX39aZH1aaHlaZ31aaH5baYZaYn5aX3dcaoBcaIlbYYpbW35cYn1ZZIBXaH1aZn9ZZn" +
            "1ZZYJZYYNZYXVZZ4ZcaYVaX4NaYIBaY4FYZYNYaYBZaIBZZIFZY3laYIZaY3dZZIdaZYBbYHxaY4BZZoBZYX9XZoRYZ3xZYoRYZnZZYX9ZZYVY" +
            "YYRbZINbZX5aZX9ZYntFYH5GYoRHaXlMZ4BQaXpSZ3dUZ4dRY4hMYYtHYoJDX35EZIVYYoJXZoBZaX5aZnlcZH5cZntdZ31cYn5dYYRaYoZYX4" +
            "NXZIVbYoBaZYFaZoJZY3dcaIBcaH1danhdYnteYYJdXohaYIVbYIBdYn9cZn9dZIZbZYBcZoJdZ4BdaX1eZHlfY4FeYIFeX4JeXoFbYYVZZINa" +
            "YYNaaIJZZoBbbH5baYBcZ3tdZH9dYHteXn5dXoZaXolXYYdXYYBYaH1YaH9ZbX1bbIFaa3tcZH1dXnpdXn5bXYZYWYZWX4hWYIFXantYaXtZbH" +
            "xZbH1Za35aZnxbX4BZXoZYX4FbXYFbYIJYZX9aZn9aZ35aa31bbH1ba31bZn9bYIZbWoVaYHtYYn5YY31XZ39WY4dVZYVWaYFYaX5XaHxXZYBX" +
            "YoVXXIBZYXxaYn5aZX1ZaoNZZYZZZYdZZoVZZ4BZZ35aZn5bXn9bXHpcYH9XYH1WY4BYaINXZYBYZ4JYZYZYZoJZa4NYZn1ZXnpaXn1ZZIRWYY" +
            "FVY4JWZYFVZXpXaXhXY35WY4lWaIVXaX5XY3hYXYZXW7ZBWdRFW9dHYGtIaGxHdVtMb1ZMam5HaYBFY3xEXotGXqdHWJxRWndTWklVZG1UaoBS" +
            "cHxSdHNQbnVRZ4lUaohVXYhUV4RTVIZVVn5VXWxXYnVWb3lVcYRSdYFSb3dVa3ZWZIpVXZJWVoZUVH9XV4FVXHxXY3pYb3hZcIFWdIFVcHtXb4" +
            "VWY4RXXIJZVYZWVYJPV4JQXnpUYoJWbXlWcXhYcYZVcX5WbIZWZH5YXIBXWIJSVm1JWF5MWnRNY3lTapFUdYtUc45TdJZSZYZTYohSXX1UXHdP" +
            "YrUvYbIxYp40ZWk8ZHFHcGdEa2ZFZndCYI4+X5Y/YZ44YaI0WYxLVohLWIZKZ3xQaWhWcX9Vb35Ya4RYaHhXY4JUY4JRX4lMWYNOWIJRV4BQYY" +
            "BRbHZVcYBUcoBWcXlYaXlXYYJVX4tSXIdRWntQW3tRWnxTYIhUbYRVb4JUboJWc3xWaX1XYoNVXIFTXH9SWntPVnpOWHhRXHtSbYpWdolYcodX" +
            "cYlWbYFYX3hVXnRVWntQWIZLVIxOW4dQYn5RaYBUcYRScn5TbolTbnxWYntWY3ZVW3lQU4lOToxQUZBSXIVTbXhUcnhWen5UcH9UcYBXZnpXY4" +
            "NVXIdSUoJQTX5TUoFTXH5Tbn9Tc3xTe35Tc3pUdIBUaIJWX4hTV4hRVnlVT3ZXVHhWYH5VaopRb4VQd4JQcn9QeH9UZoFUXYJUV39WVndQT3ZT" +
            "V3hTYoJTa4lPcoxNdoRLdIFLd4FOY4FPWn5RV3FUVldGVDBKV11MW4FLZoxNbZFOdpVOd45Oc5BMZoFNXGVPXmxLW6dJWIRMW4ZLYm9Nam9LaG" +
            "hMbXBLbXpLbItKaIdLY4xOXZFLXmlDYWZFZmZIZXFFaapJb9lJctpFbNpEZdpEXb9EWphEVmBCYWVMYWxLYXRNZ4FNaLVObNpNcNpNbdpNZpRO" +
            "XZRMWHZNWnpJWXxMXXNJXn1MY5NPaNBRbiZSciZRciZQatpRXo9QW4ZRW4BQT5k8VZw8Wag+ZJNKayZNcUlPdiZSdyZQbTdSZaBRX6dNVpNGTq" +
            "A1Up8wWKM2Y4JDdCZLeCZNeyZOeCZOayZPYqhNWYRJTpM9ZnRGZHVJYXdCYHpHXpBIaphMbJRMZpVIZYNLX4RKZXtNYnlJXHoxXIIzXIQtXIQx" +
            "X302YHM1ZncwcHstcIsucYgybHsqYH8xXo1HW4A/XKZCXK1AZyZIaDlIaztJbGZHboNMZ5VLZKBJX5tLU541UrgyXso7ZZNEdFZHb11GcVxEa1" +
            "xIbGFIZplIYqBHVoxAUXE3VW81W2U7ZF1Eb9pFcdNGdKpIc7xIbZxLZm5KXm5FU3Y6Yl4cXGAhXGUaXdodYtoZadoUa9oSaL8VZXkXZ2EaaV4b" +
            "ZmEZYYg7YYY4Y4c4Yo87XX00Znc3aHo3akY1amU5a4FCY39BXYM9an5DaYZAaoVBaIJGZaBEabpGaJtEYnJBYE1CYm9FW1xCWHdCYmNEZWtDaG" +
            "lEYHZGa8pHctpJcNFLa8RLY9pMYItIVFJBU2U8YWxOZWVQZ2FPXmZKZZNGbrRGcLxIbLxJabxMX5NNV4FKV3FJaoQlaHwrZHsnXXInW1EiXywj" +
            "XiYgYdoeaNobabceapMiaY4gbHAianAgZnMdXXUeWYEdWpoeWrsZYr0WabEYa4gdaX0la38mXl8+ZWw+Ym9AYn8+Zrw9bcRDb9o8ato5Zdo3YD" +
            "I8XT88XU4/XHtFXm9IX3JJantHY4RFa4NHaIpEZIlFZIVEZ4JHYYFGaHxGYmlIYmdJWW5FYIBDZIVDao5AaYk+Zoo/boVAaYZDXoBGYn5HYnI/" +
            "YnY9Xnk2XYM5Y4o5bIU8bIY3ZoY1a4w2Z4Y8YYFAX29BY4AzY4EzYYIvX30xX380Z4U2ZYI4ZHs3aYM4aX84ZH47ZX06YoM+YoQ5ZIE6Yn07Wn" +
            "05Yn5BZH9EZn9KbIBKaYFKZn5JZoFFU4JKVoJKXn9RY39WXX9YaX9ca4BZcIFacoBcbH9cZ39dXn9ZW29JWnRJVIY8WpI5YJw6Z4M2boQvdoEn" +
            "cYkybHxAY4RAX3JGaWg3Xm40WX43VaY2W7c1WZgzYZEyZ4wycoI1c3w9b3lGamdAX4EtYIIpXXwoXHYsX3s0aoI0bIc3cIc6bIg9ZH8/ZXpAXn" +
            "w4X39EXn8/Y35DYX9EWX9CY35LZIBLbIJTboJVboJTaIFPXoBIXX5DW31AXoA8YHwsY4AaZYESbIYYa4IRcooUb4YmYHI+W29EZnM+XoE3YoUw" +
            "aI0nZo8iZ4ofbYceYYAZaXEaZnIgYm4lVmYxWnA8WXM+YHo7ZH06ZIY4c4o9c4o+dIY9bIM5YoE3V3wyVnc1YHg6X3k9ZXtAZH8+X4E9ZYdCb4" +
            "RGbIdEa4NCYYE8X304Xn02YotFW4lAZIJCaHhDZnk5aXpAbnxDZns/ZH9AYIE8X4Q8YIZAYdpCX9o+XD01WmApal4rdGAra2UjZ3EYY8cZYdoc" +
            "YtohY9oxVUBAVmI3XHAuaX4db4oac5AScY8PbY4NaoERZXwZXHIoVVAyXns+X35AaXtFboJDaIVDbYJFaYlBYog9X4I0Yn02YXo4W3Y1YiZVYy" +
            "ZVVF5LVXpFWIxCc45BfZBAeYxAdoo9YIhCVXpLWE9TYF5IZGRGWn0/VYU3XYo0bo4ydo0udo0sd4wtYIE0VXQ6W2JBZnUrX3spXYIrXYYpW4Ql" +
            "aYUlcYcmbYYlb4UjYX4kXXYpYnQmYX0pX4AnYYQsYYUuXYIoaoIvaoEvaoAwa4EuZH0rYHsoY3wtVoI0WYUxX4Q6Y4E2YYA5aH5GbX9OcX5TcH" +
            "9RaH9MYn5JXoBCToA5SXg8U3Q8YHgwbH1HcoFaeIJeeIRgdoRfaoVbXoVOVoNBVzZZWEFZVEdYV4tPZ55DeJkjfZoZf5UrbYJGXXJSVlpXWDxX" +
            "WHY5VXg+VHo/XIM6ZYk0b4orcooodIcidIIfbHomYHUvWnMyW4AvWoInWYAkX38sX30raX8ta4ExcII8boNFa39FZ35CYH84UYI5UoI2Wn85aX" +
            "5BboBAbYBHbX9ScX5aaoBYaIBaZYJUWYJEVyZYTyZXSSZWX35Je48ohZUVjJYWfoooY0Y9VyZLSiZVUiZaaCZCViY/SWA/W6g+ZrQzarYpcKwm" +
            "cZYhb4AcbXQeYmQkXTYyR9pMSNpHPtpESXc7Z3s7g4FDiIJCi4BAhYBAdn1CXHs/RIRASIlCSNpGRJ1GVH5FaYJBdoRGgYRHhIZNf4BOcXdEY3" +
            "FHT3hFR8hJRdpMRYpLVndKbnpCc3lCfXk+gHo6foA+dIRCa4VLT45NYtpTX9pPTNpKYHE+dXM2gnM2g3Uve3gnaH8lWYMrRo88R9pRU9paVdpY" +
            "RtpYXn5OeYJGgoZHg4NBeIE4cnw5Zng6VXZFQXBRUtpSWtpSUCZNTWtIXn1Jdn9HioZMg4ZLfoNKan5KVndNSXpNcXVHc3JCbXg+Y3g6WX82XY" +
            "Q2YIk2YIsxZYovWIowXYc2aXtBcXoyaXcwYnYoWnUrWH0lX4InZ4YlaIohZoogXokjY4QobX4sbXwlX3kkVHIiTXQkVn4eZIIgbIYebYcfbIgf" +
            "ZoYfbIIlcX8oZIIyUH8sQ28lTHYlX4IlboEldIIocoEscIMvbIMoboEvboE2X4U/R4A0P1MnS3EhZn8qcX4xdn45dIBDc4NHc4VDb4U8aYY/Yo" +
            "daVKdZT6FXVIZUYHtYZ3tVaXxSbH1Sb3xXcXhXb3RWa3lWbXlGdYBMdYxNapNSXotRXohHYoxCYXw9YFo9WzxBWEZDYnBDWW1GWGJNU1xKSmJL" +
            "T3k/XosscJIrf5QmfZAhdIonb4YvZX42U4A/R3g8R3Y8SXVAZHs6cnwpdH4kcoYlcYwwc4g1eX85aoE7U4pEWYZHW4BHX3VKbHFIc3VCa31BZo" +
            "tCZ5BGaYpIanhEXn9DalNIc1hObFJMZVBPYDhNXdpOaNpLbNpPZNpOXNRSWIBQXl9LTj8gUUsmUGM7VodJbZY8fZY3hZU6hJM1f5A7ZohCSWpA" +
            "SEMnZdo6YtovT9ooQsosXIM/fGdLh15SfU1PYlJDW5s3X7U2YtgzXdpEVdpBTK08W4FCdG1HamlJa2lMbGVObWJNanFObI9NYKpHXJNcXYVYY4" +
            "BWYXxXXoJUXoJOZHxPbnZTbnVXa35caYleY41efoZTcptPaZBNXINKWGlJWiZLWyZIXCZBVyZDW2VFZnhNenVRbmFSd2FTcltRYFxMXK9JXtBP" +
            "Y9pQX9pMXNZLWcJGZFJOZVNQbGBRdmRPcXZNZX5NX4lEXJBEWZhFW5s/YJpBYZZAYYJGaGdLdns9dXtAcnw+cX5DaoBCaII/X4NCTohFSIpHSI" +
            "ZKYIJIdH1AcX8+cX4/c35Bdn1Gb31Fa31AXYA+SYhFRIpHSohIZoJLcoBGfH9HfH5KfnxIfXhOcXhMYHhFRohGQdpMPdhJSJhJZYJNfX9OfnxH" +
            "fXdEfXNBdHBLXGpNSFNKUdpQW9pSYNpSUdpPU5VLcoFNgHgdc3caZ3gdT3woUdpKX9pUWtpTXNpTZtpUZdpKZX0wcnofkn4wj3wxhnkzcntBVY" +
            "VTSo5UWIlWSoZUPItUPpFSYHtNgX84cHgwcngubXwza4I5boM9bYJCXYE2T4cyTo00VYg+X4E/bng5e31CfnpIdHlBdHlDdnxBbX5DSH9APNo+" +
            "Prg7UpFHaIxIdINEeKMyfJYsa4ojaoUmVn0wSlxGaiZShCZSYCZHQr47UK87aKo3iSYXeyYfZ4o7cpxHcJtJZ59AXatIWK5PRZVGRYczTSkbci" +
            "YSjD8ejEkkeGA3a6o+ZspAYtdDUdpKSNpOPtpFRcczWWAbekgaa4Ijb4QhaogqZYsyY4sxWro2ViZCTiY/T5Y6dnYldXoabXwZY9o0V9orQdog" +
            "PNoeQnQ4lmlIlmRAlmIzZ2o3P8U3Tdo3ato8ZyYwWyYmSSYiRFQucY4+gpxHdKBLcZxJbJVGU45FWyZJbiZCYyY/VCY1TCY2QyZDWYJYcotaeY" +
            "1bgJFbb5VbWM9XaNpQdtpJknBBhXI0cHYuUn8tPdFISNpYWNpbZNpaU9paUy9RbHtFhHRFg3VHhHNHe3RDbns+V4tCUpZKTtpTU9pWTdpVTNpM" +
            "Zn9DeXpDfnlDgHhBeHo8dH5CaIFEYoRCT41HQZVNQJNMSZBOZ4BEf3s9W3wxaHo0aXs4a340YIIvXogrZYYzZIc1XoYzY302a3wzZ3kuYYQxa3" +
            "w3aX08Z4A6WYE0YIAyZ3wvZn0uXYAwXoU3aII5a4Q0ZYlKZIhLZIRNaH9PYX5LYHxOY3hOZHhKW3pBYYBFaYNKbYZMbI1PaIZPaH9OZHlVYHRV" +
            "VnBTXIJLYIBNYXNMYIFJa4lNcItVZtopadokbtoiaNolXlMsXGs5WXM+YnM6Z29AanIxZXwoX9omd3MsbXsianwiXYEkXIs0W5ZCVoc7VYo8TY" +
            "w+YYI9fXAye3Ura3spanwoX30pX4QuYIc5ZIc0dH4taX8pWoU1WYk0XX4xbXYrbIM4a4A4XoA4XH06X308aHw2c3o/a3s2ZYM3V4g2W4o3Y4I2" +
            "Z5IoaYYnZ30mankscXcocHUqXnQ2V3k1YIIuYIEtXIkuX5IvbYgebnkcanEXZ1kYY1YcYXwfX9ogXNomWdAeZI0VYH4caIMdaXoRZ3oQY38PX4" +
            "YPXIkOY4UOYX0NXX8OaoQHa4IIY4AJaHsNZpwhYo0aX4YdV1AcXYIfg4kwh4I2dng6ZYM1Sl0cUCYYV4QaRCYjQyYcPHAcUIodd4kekoY9loVN" +
            "loRKa4IyQnAXRSYZUiYhXSYTXCYVWSYeX1IdcoIseHtPfIJedYhbWJxKUtomWtoTXiYSVXEjXY0baYkkcoQzdIBMfYdbdo5eaYxcWF5RVCY+VS" +
            "YmUiYofHRNbnpBY349UIM3Q7I9TNpCT9pEWtpMVYhHdnJDhHVIi3FSdWJCcWg4Y282VoEtT6IwUZ4xWp0/YbdLYpU/a4k2cnsvd289X241aXAz" +
            "Z3kvaoAtXIQqVIUoXI88XpNDYIk+cYIyc3kpanoojdpMftpLcGZPX25RVmlNU4VDUmwzTno3TWA1YEM/a09Hd9pLhdpQedpRcVZUYX9QVXhKVI" +
            "I/WHQ5UHYyUYIyXntCbHBLdtpPe9pReatTaZ9SYnJTVnhPW3ROXXNPVHJDVnRCXIJFa5JNcstSWoQ7YnpDaH5Dc35EdH1Mb35SXn5UY4JSYYRD" +
            "WoA9WoQ7YYRAZJUyaII2bIU2cIQ0a4A2ZYIpXoIoWH4oV2srY3snZYMsZKAyd9pFctpEcLY+an83YGg1U4w8T5Q8T4c/Wyo/YyY7bSZBctpFet" +
            "FJd9RHfNpHaotBW2s8TZo0SW0rR3IqWlM3ZE0+dCZDcdpFcK9Fb9RHd9pGbHxIXIo9UHYwUWslS3IkVYEyYHA8c4BCfm5FYpVEbINDb3hCY249" +
            "YnY9XXc2cII2ZoQxUoIvV3A4aIREaqFFX1wTZGcTaG4UbJQXb5IXapUNZJgOYJQRXowcXYoaXnEWYmMVaD0ra0csanEmbJopZ5MnZIwXaIYOY4" +
            "gNXZMTWZ0cWSYjYzsuYCYdZjAda1kbaXofZm8ba3cJa3AIZnQIXZAIXdoUXdobXNobXtonZ9osZNouW9owXGcodmgbflcaelYYaGkXVZIbU8wj" +
            "U9gjYtpMatpNbaJOdHdOendJb2lHZFVNWVJNU2ZBVaU8WsxBXtpDiIcmjIYygIY+aYZFX3tEUHlNQGBPPlhMSnBHXXk0aYYld4ggXlVDZm9Fa4" +
            "NEbdVGZs9IXdpRZtpHZbJBZnRCY248X189YUs7e6RUc6BTcJJPZGNPWytSYk9UUUY+USY0WCY6YtpEY9pLc6lRispOgMZNcqlPaFJSWUxOT4dJ" +
            "UEhATD86UCYwWSY6ZyZIecdNgoxYgIFacXtbZ4VdV4dfTmJfSlRZSFFSUpFWYZ5Yb4lYgYlXgnxYdXdZcY9cZ4FdXIBeUnVeQ2VVRWZOVXNSZp" +
            "RZcpJZgIVahWBacXZbdn1ca4dcWXpbTY1ZRcZYRshSTbRQZHZSeIBZgHNaXVNAaGY+cXg9co04bJYxaJYgXpEYWpAYW4gbXIEnYWM2Zl1CY9o8" +
            "ZNpAato6cdo4Zzo6YkowWUIuV0EuZU0oaNouZtczY9o7eolPfItOdZBHcoZDXXhEVIE9TXw5S3M4U0k1YXRAaHlEcIBRe4lffo1gdpNdaX9YW3" +
            "tTVGpPUWFER2xET3JIYYVTaolYeIxefn1agH9beoBaZIRXXH9VVH5QRnw6SHM5U49GX5pRa3NUeYZac1BXcVtUcmxTa5FRXY9OU4lKTKBGTaNB" +
            "U69HanZOc5xUdzxVe3xEeX1BdYA/Zos9W4k4TiYsTiYjTiYpVs42XnA9doREdIBEb4ZJdpNJbJxFYJpBVsM7WSYqYSYcWiYdVyYwXZE1bp9Bc4" +
            "pFZWlTaHVReIxSbZdNX5dIYto6ayY1ZiY0XNozWpE/WX1GXWlPYLAyaZ4yaJkyZokyYWspZWMWZ2cQZmgMY3gNYY0aYJwnYq0xWqY8Xpo8Z240" +
            "eVc5eE08aj86YlY2XU41X2gpYYwnXaUsWqQ3Vzg8YFE5a2Axcmk1bHo2aMM4Y9o2aNoxYNorXlshYC8mXjE8a6U9aZo4bYUwcnI1Z0A3UiZBTS" +
            "ZDT048WHMzbYAuc5Q1b5k9iJpXgZZUd4dOZV5HVjtGRjNJRDRORTRHTjdFYIlDcopMhZZUfphafpNcc4JbbHdaWWZaTTtcUDtbSTxTUEVRX5BX" +
            "bYxWfI5ZbNpcdXNcam1daIReWJJgTWVhTGRgTmldYYRVbZJUd4hZe4pbcGtcbWNba5pdaIJeV3teUH1hTXRhU31dYYNab4lYdpBadHpac2VccH" +
            "hda4ZcY4JdVXReUINfSo9gUo5cXYdWbX5XeYlaenVbaWBRZXRLbnFOaIVMX45JX5JIX5c0W5o0XZI9ZntJa2NTZ1tRZoFBY4g+Z41Da9ZBadpA" +
            "YXdAWms3W244Y3Y7aX9EaHhIYoFIY3tJZpBIZZlGZ7pGZKJFX5dAX39BYXxEZ2pEZWxNam9VY3VNcJlSb6dNa7BKZbRIWaNGVD1IVkhFVk1CY2" +
            "hEZXxJb3xPcqFSfntge3pgcIJfY4FeWIReUXpeS3RaTHxYWoVYZJJbcIFdd4Nfe3dbdXRabXNaW5BZW4JZU31XUI1ZU4xYW31VZoRXbY9aenRc" +
            "fHdPdnpMa4FHWYk/WZ9CUpRAUYs+UYtAWZZBamdJcnRPenlPdnhRc31RcoZFYJI/WahBWKdBVpdAUoM6XIU9Y3NEamtOdHRQbo5Uc31UcJVNZI" +
            "tDXE87WNo5UyY4ViY0YT89ZplIZ4xPb4lWZjY+aD4+bj9EbEk/ZZgzXqQxXMUwXLUwX4c0Z2k8ZGVBY09CZV5CY2RDaWhGaJQ+aLQ0Xb84WdA8" +
            "XdgwXqozZ3Y9a2tHbF1HcIAvb34zdYA8cYRAbYhBU7FDStlDS5M/V3s4YXY5b3g6cn03VX0uXIIxaZo2eps/doREXyZDWDBJXFNCa2w5bYA6ZH" +
            "07WYQ1fI1IcoxFbZFJY4hOViZMSSZJRiZMTC9LWmRFanRMeX5TgolQbr1edaRfcoRdZYlZVWxYTFxaSURaTFtWXWtJcHZJenlXeZBbfoNdhodb" +
            "bZBWYYBYTYRbRNpaSdpcUCZYV15WbmVbcnhcf39efnc+foxFbFs3Y4NDU4VMSZtQS8xSUNpQXJ1MaYNQcWpHenxDfX5Dc4A/enc8W3xCTntKQX" +
            "ZQP35RS4RSYYxPc4RKgn9FfoZFbIY9bIg5aNo5aiY/Z9pBXbtCW4xCX4VAZXtAX3FMYH1HZ3U/ans4answanozaKVCYs5RX9pHWZNBXINFZHRI" +
            "Y4JSZWpDaHI7Xng/V3Q8YXxDY4dQYJVZXp1HXqNEX3ZLb3pXcnlacHRdbHBVeoNidoRhb4ddaYxaV4RZSiZWSyZRUDhTYW5XZYdbcXhfd3xhfG" +
            "RXfGlXd3lUY3xTW71UTrtbSK1aSpVYXGRQZKNQcnFSdGVWeH9Yd3dXb3xXYnxWVkFUSyZaTJJaUZhXYYNWaXpTcJNVd4RZfoBYc4BVaYJSXHZL" +
            "U4FLTtJVTYFVUHxSYYdTbWtRdnxUeIZZdIFVa3tSaJ9JX5dBWHo5Vo06UWw9VWhBYoFEaoJPcnpWeIBVcGhQcWBNbopJY49EYKJBWbFDUZxAWJ" +
            "hBXY1LYoZYbG9bc2lWZXBFZXo9b29FanxFY45DX5pGVrU+WppEX4VMaHZQaHVMa3VHaGtAa3I9eXdHcI1DaLxGWIpCU9pAVZ5EXIhMY35XZX1M" +
            "Z2xIZ3g6aYIzdXpBcoREa5NHWKpAU9o/VpY/XnxHZHJVZ3lDZXU6b3E0a3swb346bYxCZ5tHVq1BUtRCVaJBXIpGY3tWaHVDbXI2iH4sd38pb4" +
            "8rYbg5WNpHSyZGR9pBSmZCV3JAYHQ7c3Yzg34we3JJeHFKan1KXoFJUMJJTdpHTdpKUdpJXNhLZm9TdHVVhW5TbUw5al9BXJ4+U4hHT9NTWdpJ" +
            "YtpQYsJXYH5YbnhZeV1XdV1IaYc5dZNBaYZAZ3VJYHpRWXBJV9pKWX1TXX5VantYao9NaXhDciY+bWhCZFFDY4pFW4xLXIxCV3ZJXFxWZIRWaI" +
            "xbbH9SaotDaHYzZHU3XoNCX9o+X9pHY9pDYHBCXnpMa9pVbdpWa3lIY3wzZns3YHpCXnNMYIJGXopJX4VLX3tDZYRObodXcYtWaH1BZH42YYAl" +
            "XYMuZXQzYno7XoFDYqxPWyZMYHpHaHdKcIpKcYI4ZYMtcHpOZnhHZH1GYHtHWJBTV9BQUtpQWNpVZIZWbnpWeXRbdXRYe39KeoRKbIlNY45MVI" +
            "g3Tn41TnE+UXNLYHxSaHpOb4VJdX5IfYBbc4NZcIJWZYBTU4VVRmpVSH5VT31XX39WboJWdH5Xen5ZeCZadVJcb1hcZWNdW45eTX1fScNfT8xf" +
            "YCZcabJabmBaeX9aem5UeXhVd5NXZIdTWnpRUNpTSMVQSYJRWYJTY3xVcHhVfXxWcGVec2dda5VbZKlZWyZZVtpWUyZSUrtZYIdYaKRabHxadX" +
            "Jba2dOa2dMZnJMY6hMXNpRW9pOVtpHWddTYZFYaZpbcWhccW9YbYg9aItCbYJIa9pHZiZMXyZMVyZEVtpLWcNRYIVUaYBDcH9Aa4UvY4UzaXY5" +
            "b30/Y5JEX45IWMFJWX5MYYBSZXNMZ343anwwcYEnaYQoboEtdT83ZCZDXCZEUtpDT65HU6JNX4ZRbYQ2coIqb4snZocrZHkwYVs5XzlEXi5GW3" +
            "ZJXV9JXYNNaINObY05b44uYto6Y9pBZL1GW5NFZoZMZntJZG1OZHFTZk1XYyZaaiZQZiZA");

        internal static bool TryGet(float latitude, float longitude, float3[] months
#if TESTCONTROL
            , out int knownPoint
#endif
            )
        {
#if TESTCONTROL
            knownPoint = -1;
#endif
            if (!math.isfinite(latitude) || !math.isfinite(longitude) || (latitude == 0f && longitude == 0f))
                return false;

            for (int i = 0; i < s_KnownPoints.Length; i++)
            {
                float2 difference = math.abs(s_KnownPoints[i] - new float2(latitude, longitude));
                if (math.cmax(difference) > KnownRadius)
                    continue;
#if TESTCONTROL
                knownPoint = i;
#endif
                for (int month = 0; month < Months; month++)
                    months[month] = Read(i, month);
                return true;
            }

            float row = math.clamp((latitude - FirstLatitude) / LatitudeStep, 0f, GridRows - 1);
            float column = (longitude - FirstLongitude) / LongitudeStep;
            column -= math.floor(column / GridColumns) * GridColumns;
            int row0 = math.min((int)row, GridRows - 2);
            int column0 = (int)column % GridColumns;
            int column1 = (column0 + 1) % GridColumns;
            const float lastLatitude = FirstLatitude + (GridRows - 1) * LatitudeStep;
            bool southPole = latitude < FirstLatitude;
            float poleBlend = math.saturate(southPole
                ? math.unlerp(FirstLatitude, -90f, latitude)
                : math.unlerp(lastLatitude, 90f, latitude));
            int poleRow = southPole ? 0 : GridRows - 1;
            for (int month = 0; month < Months; month++)
            {
                if (poleBlend == 1f)
                {
                    months[month] = AverageRow(poleRow, month);
                    continue;
                }
                float3 south = math.lerp(ReadGrid(row0, column0, month), ReadGrid(row0, column1, month), math.frac(column));
                float3 north = math.lerp(ReadGrid(row0 + 1, column0, month), ReadGrid(row0 + 1, column1, month), math.frac(column));
                months[month] = math.lerp(south, north, row - row0);
                if (poleBlend > 0f)
                    months[month] = math.lerp(months[month], AverageRow(poleRow, month), poleBlend);
            }
            return true;
        }

#if TESTCONTROL
        private static readonly string[] s_KnownNames =
        {
            "Brisbane", "Finland-Savo", "Patagonia", "Cyclades", "Iceland", "Texas-Amarillo", "Shanghai",
            "Scottish-Highlands", "Innsbruck", "Canterbury-NZ", "Colorado-Grand-Mesa", "San-Francisco", "Tampere"
        };

        internal static (string Name, float Kilometres) SurveySource(float latitude, float longitude, int knownPoint)
        {
            if (knownPoint >= 0)
                return (s_KnownNames[knownPoint], DistanceKm(latitude, longitude, s_KnownPoints[knownPoint]));

            // The grid interpolates several nodes. Report the distance to the nearest sampled node.
            float column = math.round((longitude - FirstLongitude) / LongitudeStep);
            float nearestLongitude = FirstLongitude + LongitudeStep * column;
            float distance = float.PositiveInfinity;
            for (int row = 0; row < GridRows; row++)
                distance = math.min(distance, DistanceKm(latitude, longitude,
                    new float2(FirstLatitude + LatitudeStep * row, nearestLongitude)));
            return ("grid", distance);
        }

        private static float DistanceKm(float latitude, float longitude, float2 point)
        {
            float2 halfDelta = math.sin(math.radians(point - new float2(latitude, longitude)) * 0.5f);
            float haversine = halfDelta.x * halfDelta.x +
                math.cos(math.radians(latitude)) * math.cos(math.radians(point.x)) * halfDelta.y * halfDelta.y;
            return 6371f * 2f * math.asin(math.sqrt(math.saturate(haversine)));
        }
#endif

        private static float3 AverageRow(int row, int month)
        {
            float3 sum = default;
            for (int column = 0; column < GridColumns; column++)
                sum += ReadGrid(row, column, month);
            return sum / GridColumns;
        }

        private static float3 ReadGrid(int row, int column, int month) =>
            Read(s_KnownPoints.Length + row * GridColumns + column, month);

        private static float3 Read(int point, int month)
        {
            int index = point * BytesPerPoint + month * 3;
            return new float3(s_Data[index] / 100f, s_Data[index + 1] - 128f, s_Data[index + 2] / 100f);
        }
    }
}

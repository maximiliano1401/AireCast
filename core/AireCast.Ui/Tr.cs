// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using AireCast.Core.Localization;
using Avalonia.Markup.Xaml;

namespace AireCast.Ui;

/// <summary>Un texto traducido en la vista: <c>{ui:Tr 'ui.share'}</c>. El idioma se elige al arrancar.</summary>
public sealed class Tr(string key) : MarkupExtension
{
    public string Key { get; set; } = key;

    public override object ProvideValue(IServiceProvider serviceProvider) => Texts.Get(Key);
}

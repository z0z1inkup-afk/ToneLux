using System;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Reflection;
using System.Windows;

namespace EarTrumpet.UI.Themes
{
    class ThemeBindingInfo<T> : IThemeBindingListener
    {
        private sealed class PropertyAccessor
        {
            private readonly DependencyProperty _dp;
            private readonly PropertyInfo _propInfo;

            public PropertyAccessor(DependencyProperty dp, PropertyInfo propInfo)
            {
                _dp = dp;
                _propInfo = propInfo;
            }

            public object GetValue(DependencyObject element)
            {
                if (_dp != null)
                {
                    return element.GetValue(_dp);
                }
                return _propInfo != null ? _propInfo.GetValue(element) : null;
            }

            public void SetValue(DependencyObject element, object value)
            {
                if (_dp != null)
                {
                    element.SetValue(_dp, value);
                    return;
                }
                if (_propInfo != null)
                {
                    _propInfo.SetValue(element, value);
                }
            }
        }

        private static readonly ConcurrentDictionary<Tuple<Type, string>, PropertyAccessor> s_accessors =
            new ConcurrentDictionary<Tuple<Type, string>, PropertyAccessor>();

        private readonly string _propertyName;
        private readonly string _value;
        private readonly Func<DependencyObject, string, T> _applyCallback;
        private WeakReference<DependencyObject> _element;
        private bool _isAttached;
        private bool _isRegisteredListener;
        private bool _isDisposed;
        private T _initialValue;

        public ThemeBindingInfo(DependencyObject element, string value, string propertyName, Func<DependencyObject, string, T> applyCallback)
        {
            _propertyName = propertyName;
            _element = new WeakReference<DependencyObject>(element);
            _value = value;
            _applyCallback = applyCallback;

            ApplyValue(element);

            // 仅当元素尚未挂入带 Options.Source 的视觉树时才订阅 Loaded
            if (!_isAttached)
            {
                if (element is FrameworkElement)
                {
                    ((FrameworkElement)element).Loaded += Element_Loaded;
                }
                else if (element is FrameworkContentElement)
                {
                    ((FrameworkContentElement)element).Loaded += Element_Loaded;
                }
            }
        }

        public void Leaving()
        {
            _isDisposed = true;
            DependencyObject element;
            if (_element != null && _element.TryGetTarget(out element))
            {
                UnregisterLoaded(element);

                if (_isAttached)
                {
                    WritePropertyValue(element, _initialValue);
                }
            }

            _isAttached = false;
            _element = null;
            _initialValue = default(T);
        }

        private void Element_Loaded(object sender, RoutedEventArgs e)
        {
            DependencyObject element;
            if (!_isDisposed && _element != null && _element.TryGetTarget(out element))
            {
                UnregisterLoaded(element);
                ApplyValue(element);
            }
        }

        private void UnregisterLoaded(DependencyObject element)
        {
            if (element is FrameworkContentElement)
            {
                ((FrameworkContentElement)element).Loaded -= Element_Loaded;
            }
            else if (element is FrameworkElement)
            {
                ((FrameworkElement)element).Loaded -= Element_Loaded;
            }
        }

        public void ApplyValue(DependencyObject element)
        {
            if (_isDisposed || element == null)
            {
                return;
            }

            var type = Options.GetSource(element);
            if (type != null)
            {
                if (!_isAttached)
                {
                    _isAttached = true;
                    _initialValue = (T)ReadPropertyValue(element);
                }
                WritePropertyValue(element, _applyCallback.Invoke(element, _value));

                if (!_isRegisteredListener && Manager.Current != null)
                {
                    _isRegisteredListener = true;
                    Manager.Current.RegisterWeakListener(this);
                }
            }
        }

        bool IThemeBindingListener.OnThemeChanged()
        {
            DependencyObject element;
            if (_isDisposed || _element == null || !_element.TryGetTarget(out element))
            {
                return false;
            }

            WritePropertyValue(element, _applyCallback.Invoke(element, _value));
            return true;
        }

        private PropertyAccessor GetAccessor(DependencyObject element)
        {
            var key = Tuple.Create(element.GetType(), _propertyName);
            return s_accessors.GetOrAdd(key, k =>
            {
                DependencyPropertyDescriptor descriptor = DependencyPropertyDescriptor.FromName(k.Item2, k.Item1, k.Item1);
                DependencyProperty dp = descriptor != null ? descriptor.DependencyProperty : null;
                PropertyInfo propInfo = dp == null ? k.Item1.GetProperty(k.Item2, BindingFlags.Public | BindingFlags.Instance) : null;
                return new PropertyAccessor(dp, propInfo);
            });
        }

        private object ReadPropertyValue(DependencyObject element) => GetAccessor(element).GetValue(element);
        private void WritePropertyValue(DependencyObject element, object value) => GetAccessor(element).SetValue(element, value);
    }
}
